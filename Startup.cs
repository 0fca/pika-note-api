using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi.Models;
using OpenIddict.Client;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using PikaNoteAPI.Application.Extensions;
using PikaNoteAPI.Application.Controllers;
using PikaNoteAPI.Application.Middlewares;
using PikaNoteAPI.Domain;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Adapters.Http.Repositories;
using PikaNoteAPI.Infrastructure.Services.Chat;
using PikaNoteAPI.Infrastructure.Services.Security;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace PikaNoteAPI
{
    public class Startup
    {
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        private IConfiguration Configuration { get; }

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddDistributedMemoryCache();
            services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode =
                        StatusCodes.Status401Unauthorized;

                    return Task.CompletedTask;
                };

                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode =
                        StatusCodes.Status403Forbidden;

                    return Task.CompletedTask;
                };
            });
            
            services.Configure<CookiePolicyOptions>(options =>
            {
                options.CheckConsentNeeded = context => true;
                options.MinimumSameSitePolicy = SameSiteMode.None;
                options.Secure = CookieSecurePolicy.Always;
                options.ConsentCookie.Domain = Configuration["CookieDomain"];
            });

            services.AddOpenIddict()
                .AddClient(o =>
                {
                    o.AllowClientCredentialsFlow();
                    o.UseSystemNetHttp()
                        .SetProductInformation(typeof(Program).Assembly);
                    o.AddRegistration(new OpenIddictClientRegistration
                    {
                        RegistrationId = "base",
                        ClientId = Configuration["ClientId"],
                        ClientSecret = Configuration["ClientSecret"],
                        Issuer = new Uri(Configuration["Authority"], UriKind.Absolute)
                    });
                });

            services.AddAuthorization(options =>
            {
                options.AddPolicy("AdministratorOrModerator", policy =>
                    policy.RequireAssertion(context =>
                    {
                        var roleClaims = context.User.FindAll(ClaimTypes.Role).Select(c => c.Value);
                        var allowed = roleClaims.Contains("Administrator") || roleClaims.Contains("Moderator");
                        if (!allowed && context.Resource is HttpContext http
                            && http.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()
                                ?.ControllerTypeInfo.AsType() == typeof(AttachmentController))
                        {
                            var mapping = http.Items[MapJwtClaimsToIdentityMiddleware.RoleDiagnosticsKey] as RoleMappingDiagnostics;
                            http.Response.Headers["X-Pika-Auth-Diagnostic-Id"] = http.TraceIdentifier;
                            http.RequestServices.GetRequiredService<ILogger<Startup>>().LogWarning(
                                "Attachment role policy denied the request. Diagnostic ID: {DiagnosticId}; fingerprint: {Fingerprint}; token type: {TokenType}; iat in JWT payload: {HasIat}; identity cookie present: {CookiePresent}; identity cookie count: {CookieCount}; mapped authenticated identity present: {IdentityPresent}; realm_access in JWT payload: {RealmAccessInPayload}; aud in JWT payload: {AudienceInPayload}; realm_access present: {RealmAccessPresent}; realm_roles present: {RealmRolesPresent}; required role mapped: {RequiredRoleMapped}; required role mapped ignoring case: {CaseInsensitiveRoleMapped}.",
                                http.TraceIdentifier,
                                mapping?.Fingerprint,
                                mapping?.TokenType,
                                mapping?.HasIat,
                                http.Request.Cookies.ContainsKey(".AspNet.Identity"),
                                CountIdentityCookies(http.Request),
                                context.User.Identities.Any(identity => identity.IsAuthenticated),
                                mapping?.RealmAccessInPayload,
                                mapping?.AudienceInPayload,
                                mapping?.RealmAccessPresent,
                                mapping?.RealmRolesPresent,
                                mapping?.RequiredRoleMapped,
                                mapping?.CaseInsensitiveRoleMapped);
                        }
                        return allowed;
                    }));
            });
            services.AddHealthChecks();
            services.AddCors(options => options.AddPolicy("Base", builder =>
            {
                builder
                    .AllowCredentials()
                    .WithOrigins("http://note.cloud.localhost:8080", "https://note.lukas-bownik.net", "https://note.cloud.localhost:8443")
                    .AllowAnyMethod()
                    .AllowAnyHeader();
            }));
            services.AddSwaggerGen(c =>
                {
                    c.SwaggerDoc("v1", new OpenApiInfo
                    {
                        Title = "PikaNote API",
                        Version = "v1.0",
                        Description = "Simple REST API for PikaCloud subsystem PikaNote",
                        Contact = new OpenApiContact
                        {
                            Name = "0fca",
                            Email = "lukasbownik99@gmail.com",
                            Url = new Uri("https://note.lukas-bownik.net/")
                        }
                    });
                }
            );
            
            services.AddTransient<ISecurityService, SecurityService>();
            services.AddHttpContextAccessor();
            services.AddSingleton<IChatToolService, ChatToolService>();
            services.AddTransient<BucketRepository>();
            services.AddSingleton<NoteStorageHttpClient>();
            services.AddDataProtection();
            services.AddSingleton<INotes>(serviceProvider =>
                InitializeCosmosClientInstanceAsync(
                    serviceProvider.GetRequiredService<IDataProtectionProvider>())
                    .GetAwaiter().GetResult());
            services.AddSingleton<IBuckets, Buckets>();
            services.AddControllers();
        }

        internal static int CountIdentityCookies(HttpRequest request)
        {
            return request.Headers.Cookie
                .SelectMany(header => (header ?? string.Empty).Split(';'))
                .Count(pair =>
                {
                    var separator = pair.IndexOf('=');
                    return separator >= 0
                        && string.Equals(pair[..separator].Trim(), ".AspNet.Identity", StringComparison.Ordinal);
                });
        }

        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            if (Configuration.GetValue<bool>("Keycloak:Diagnostics:Enabled"))
            {
                var logger = app.ApplicationServices.GetRequiredService<ILogger<Startup>>();
                logger.LogWarning("JWT parser assemblies: Jwt={Jwt}, Tokens={Tokens}, JsonWebTokens={JsonWebTokens}",
                    typeof(System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler).Assembly.FullName,
                    typeof(Microsoft.IdentityModel.Tokens.SecurityToken).Assembly.FullName,
                    typeof(Microsoft.IdentityModel.JsonWebTokens.JsonWebToken).Assembly.FullName);
            }
            app.UseConfigureNotesStorageHttpClient();
            app.UseRouting();
            app.UseOiddictAuthenticationCookieSupport();
            app.UseAuthentication();
            app.UseEnsureJwtBearerValid();
            app.UseMapJwtClaimsToIdentity();

            app.UseCors("Base");
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }

            app.UseSwagger();
            app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "PikaNote API"));
            //app.UseHttpsRedirection();
            app.UseAuthorization();
            app.UseMiddleware<NoteFileStorageSecurity>();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
                endpoints.MapHealthChecks("/health");
            });
        }

        private async Task<Notes> InitializeCosmosClientInstanceAsync(
            IDataProtectionProvider dataProtectionProvider)
        {
            var client = new CosmosClient(Configuration.GetConnectionString("Main"));
            var databaseName = this.Configuration["DatabaseName"];
            var containerName = this.Configuration["ContainerName"];
            var noteRepository = new NoteRepository(client, databaseName, containerName);
            var noteFileRepository = new NoteFileRepository(this.Configuration);
            var noteService = new Notes(noteRepository, noteFileRepository, dataProtectionProvider, Configuration);
            var database = await client.CreateDatabaseIfNotExistsAsync(databaseName);
            await database.Database.CreateContainerIfNotExistsAsync(containerName, "/id");
            return noteService;
        }
    }
}
