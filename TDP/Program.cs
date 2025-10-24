using TDP.BLL;
using TDP.BLL.Services;
using TDP.BLL.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using TDP.BLL.Extensions;
using Hangfire;
using log4net;
using log4net.Config;

namespace TDP.Web
{
    public class Program
    {
        public static void Main(string[] args)
        {
            // Configure log4net
            var logRepository = LogManager.GetRepository(typeof(Program).Assembly);
            XmlConfigurator.Configure(logRepository, new FileInfo("log4net.config"));
            
            // Test log4net configuration
            var testLogger = LogManager.GetLogger(typeof(Program));
            testLogger.Info("log4net is now configured and working!");
            testLogger.Warn("This is a test warning message");
            testLogger.Error("This is a test error message");
            
            var builder = WebApplication.CreateBuilder(args);

            // Register DbContext with retry policy for Azure
            builder.Services.AddDbContext<TdpDbContext>(options =>
            {
                var connectionString = builder.Configuration.GetConnectionString("TdpDatabase");
                options.UseSqlServer(connectionString, sqlOptions =>
                {
                    sqlOptions.EnableRetryOnFailure(
                        maxRetryCount: 3,
                        maxRetryDelay: TimeSpan.FromSeconds(30),
                        errorNumbersToAdd: null);
                });
            });

            // Register Repository and Services dynamically
            builder.Services.AddBLLServices();

            // Configure Hangfire with retry policy
            builder.Services.AddHangfire(config => config
                .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                .UseSimpleAssemblyNameTypeSerializer()
                .UseRecommendedSerializerSettings()
                .UseSqlServerStorage(builder.Configuration.GetConnectionString("TdpDatabase"), new Hangfire.SqlServer.SqlServerStorageOptions
                {
                    CommandBatchMaxTimeout = TimeSpan.FromMinutes(5),
                    SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5),
                    QueuePollInterval = TimeSpan.Zero,
                    UseRecommendedIsolationLevel = true,
                    DisableGlobalLocks = true
                }));

            builder.Services.AddHangfireServer();

            // Configure JWT Authentication
            var jwtSettings = builder.Configuration.GetSection("JwtSettings");
            var secretKey = jwtSettings["SecretKey"];

            builder.Services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = jwtSettings["Issuer"],
                    ValidAudience = jwtSettings["Audience"],
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
                    ClockSkew = TimeSpan.Zero
                };
            });

            // Add CORS service
            builder.Services.AddCors(options =>
            {
                options.AddPolicy("AllowAngularApp",
                    policy =>
                    {
                        policy.WithOrigins(
                                "http://localhost:4200",
                                "https://tdpweb20251018015650-hpe8cabvhtcra7ag.centralus-01.azurewebsites.net"
                              )
                              .AllowAnyHeader()
                              .AllowAnyMethod()
                              .AllowCredentials();
                    });
                
            });

            builder.Services.AddControllers();
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo { Title = "TDP API", Version = "v1" });
                
                // Configure JWT Authentication for Swagger
                c.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
                {
                    Description = "JWT Authorization header using the Bearer scheme. Example: \"Authorization: Bearer {token}\"",
                    Name = "Authorization",
                    In = Microsoft.OpenApi.Models.ParameterLocation.Header,
                    Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
                    Scheme = "Bearer",
                    BearerFormat = "JWT"
                });

                c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
                {
                    {
                        new Microsoft.OpenApi.Models.OpenApiSecurityScheme
                        {
                            Reference = new Microsoft.OpenApi.Models.OpenApiReference
                            {
                                Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                                Id = "Bearer"
                            }
                        },
                        new string[] {}
                    }
                });
            });

            var app = builder.Build();

            // Automatic database migration on startup with better error handling
            using (var scope = app.Services.CreateScope())
            {
                var services = scope.ServiceProvider;
                try
                {
                    var context = services.GetRequiredService<TdpDbContext>();
                    var logger = services.GetRequiredService<ILogger<Program>>();
                    
                    logger.LogInformation("Starting database migration...");
                    
                    // Test connection first
                    if (context.Database.CanConnect())
                    {
                        logger.LogInformation("Database connection successful. Running migrations...");
                        context.Database.Migrate();
                        logger.LogInformation("Database migration completed successfully.");
                    }
                    else
                    {
                        logger.LogError("Cannot connect to database. Please check your connection string.");
                    }
                }
                catch (Exception ex)
                {
                    var logger = services.GetRequiredService<ILogger<Program>>();
                    logger.LogError(ex, "An error occurred while migrating the database. Error: {ErrorMessage}", ex.Message);
                    
                    // Don't stop the application if migration fails
                    // This allows the app to start even if database is not available
                }
            }

            // Configure the HTTP request pipeline.
            if (app.Environment.IsDevelopment())
            {
                app.UseSwagger();
                app.UseSwaggerUI(c =>
                {
                    c.SwaggerEndpoint("/swagger/v1/swagger.json", "TDP API v1");
                    // Swagger UI URL Options:
                    // c.RoutePrefix = string.Empty; // Serves at: https://localhost:44362/
                    // c.RoutePrefix = "swagger"; // Serves at: https://localhost:44362/swagger/index.html (DEFAULT)
                    // c.RoutePrefix = "api-docs"; // Serves at: https://localhost:44362/api-docs/index.html
                });
            }

            app.UseHttpsRedirection();

            // Configure Hangfire Dashboard
            app.UseHangfireDashboard("/hangfire", new DashboardOptions
            {
                Authorization = new[] { new HangfireAuthorizationFilter() }
            });

            // Use CORS middleware (must come before Authentication/Authorization)
            app.UseCors("AllowAngularApp");

            // Add Authentication and Authorization middleware
            app.UseAuthentication();
            app.UseAuthorization();

            // 👇 Add these for Angular
            app.UseDefaultFiles();
            app.UseStaticFiles();

            app.MapControllers();

            // 👇 Fallback for Angular client-side routes
            app.MapFallbackToFile("index.html");


            app.Run();
        }
    }
}
