using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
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
using OpenIddict.Abstractions;
using OpenIddict.Validation;
using OpenIddict.Validation.AspNetCore;
using OpenIddict.Validation.SystemNetHttp;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using PikaNoteAPI.Application.Extensions;
using PikaNoteAPI.Application.Controllers;
using PikaNoteAPI.Application.Middlewares;
using PikaNoteAPI.Domain;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.ConfirmedActions;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Adapters.Http.Repositories;
using PikaNoteAPI.Infrastructure.Services.Chat;
using PikaNoteAPI.Infrastructure.Services.Security;
using PikaNoteAPI.Infrastructure.Services.Pdf;
using PikaNoteAPI.Application.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization.Policy;
using static OpenIddict.Validation.OpenIddictValidationEvents;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using PikaNoteAPI.Infrastructure.Adapters.Database.NoteAsk;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Net.Http;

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
            services.AddLogging(builder => builder.AddFilter("OpenIddict", LogLevel.Warning));
            services.AddSingleton<ILogger<OpenIddictValidationDispatcher>, SafeOpenIddictLogger<OpenIddictValidationDispatcher>>();
            services.AddSingleton<ILogger<OpenIddictClientDispatcher>, SafeOpenIddictLogger<OpenIddictClientDispatcher>>();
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

            var validationSettings = new UserTokenValidationSettings(Configuration);
            services.AddSingleton(validationSettings);
            var serviceClient = ServiceClientSettings.Resolve(Configuration);
            var clientIssuer = Uri.TryCreate(Configuration["Authority"], UriKind.Absolute, out var configuredIssuer)
                ? configuredIssuer : new Uri("https://identity.invalid/");
            var openIddict = services.AddOpenIddict();
            openIddict.AddClient(o =>
            {
                o.AllowClientCredentialsFlow();
                o.UseSystemNetHttp()
                    .SetProductInformation(typeof(Program).Assembly);
                o.AddRegistration(new OpenIddictClientRegistration
                {
                    RegistrationId = "base",
                    ClientId = serviceClient.ClientId,
                    ClientSecret = serviceClient.ClientSecret,
                    Issuer = clientIssuer
                });
                var ask = Configuration.GetSection("NoteAsk").Get<NoteAskOptions>() ?? new();
                if (ask.Enabled && !string.IsNullOrWhiteSpace(ask.ChatClientId)
                    && !string.IsNullOrWhiteSpace(ask.ChatClientSecret)
                    && Uri.TryCreate(ask.ChatIssuer, UriKind.Absolute, out var chatIssuer)
                    && chatIssuer.Scheme == "https")
                    o.AddRegistration(new OpenIddictClientRegistration
                    {
                        RegistrationId = "note-ask-inference",
                        ClientId = ask.ChatClientId,
                        ClientSecret = ask.ChatClientSecret,
                        Issuer = chatIssuer,
                        Scopes = { "note-ask:infer" }
                    });
            });
            openIddict.AddValidation(options =>
            {
                options.SetIssuer(validationSettings.Issuer);
                options.AddAudiences(validationSettings.Audience);
                options.UseIntrospection()
                    .SetClientId(validationSettings.ClientId)
                    .SetClientSecret(validationSettings.ClientSecret);
                options.UseSystemNetHttp(http =>
                {
                    http.ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(10));
                    http.ConfigureHttpClientHandler(handler => handler.AllowAutoRedirect = false);
                    http.Configure(settings => settings.HttpResiliencePipeline = null);
                });
                options.UseAspNetCore();
                options.AddEventHandler<ExtractIntrospectionResponseContext>(builder => builder
                    .UseScopedHandler<IntrospectionResponseGuard>()
                    .SetOrder(OpenIddictValidationSystemNetHttpHandlers
                        .DecompressResponseContent<ExtractIntrospectionResponseContext>.Descriptor.Order - 1000));
                options.AddEventHandler<HandleIntrospectionResponseContext>(builder => builder
                    .UseInlineHandler(context =>
                    {
                        if ((bool?)context.Response["active"] is true)
                        {
                            var issuer = (string?)context.Response["iss"];
                            var expiry = (string?)context.Response["exp"];
                            var notBefore = (string?)context.Response["nbf"];
                            var tokenType = (string?)context.Response["typ"];
                            if (!Uri.TryCreate(issuer, UriKind.Absolute, out var actualIssuer)
                                || actualIssuer != validationSettings.Issuer
                                || !long.TryParse(expiry, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixExpiry)
                                || unixExpiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                                || string.Equals(tokenType, "Refresh", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(tokenType, "Offline", StringComparison.OrdinalIgnoreCase)
                                || (notBefore is not null &&
                                    (!long.TryParse(notBefore, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixNotBefore)
                                     || unixNotBefore > DateTimeOffset.UtcNow.ToUnixTimeSeconds())))
                                context.Reject(error: OpenIddictConstants.Errors.InvalidToken);
                        }
                        return ValueTask.CompletedTask;
                    })
                    .SetOrder(OpenIddictValidationHandlers.Introspection.ValidateWellKnownParameters.Descriptor.Order + 500));
            });

            services.AddAuthorization(options =>
            {
                var scheme = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
                options.DefaultPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder(scheme)
                    .RequireAuthenticatedUser().Build();
                options.AddPolicy("AdministratorOrModerator", policy =>
                    policy.AddAuthenticationSchemes(scheme).RequireAuthenticatedUser().RequireAssertion(context =>
                    {
                        var roleClaims = context.User.Identities.Where(identity => identity.IsAuthenticated)
                            .SelectMany(identity => identity.FindAll(ClaimTypes.Role)).Select(c => c.Value);
                        var allowed = roleClaims.Contains("Administrator") || roleClaims.Contains("Moderator");
                        if (!allowed && context.Resource is HttpContext http)
                        {
                            var mapping = http.Items[ValidatedRoleMapper.DiagnosticsKey] as RoleMappingDiagnostics;
                            var isAttachment = http.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()
                                ?.ControllerTypeInfo.AsType() == typeof(AttachmentController);
                            http.Response.Headers["X-Pika-Auth-Diagnostic-Id"] = http.TraceIdentifier;
                            http.RequestServices.GetRequiredService<ILogger<Startup>>().LogWarning(
                                "{PolicyScope} role policy denied the request. Diagnostic ID: {DiagnosticId}; identity cookie present: {CookiePresent}; identity cookie count: {CookieCount}; validated authenticated identity present: {IdentityPresent}; validated audience present: {AudiencePresent}; realm_access present: {RealmAccessPresent}; realm_roles present: {RealmRolesPresent}; required role mapped: {RequiredRoleMapped}; required role mapped ignoring case: {CaseInsensitiveRoleMapped}.",
                                isAttachment ? "Attachment" : "User",
                                http.TraceIdentifier,
                                CountIdentityCookies(http.Request) > 0,
                                CountIdentityCookies(http.Request),
                                context.User.Identities.Any(identity => identity.IsAuthenticated),
                                context.User.GetAudiences().Length > 0,
                                mapping?.RealmAccessPresent,
                                mapping?.RealmRolesPresent,
                                mapping?.RequiredRoleMapped,
                                mapping?.CaseInsensitiveRoleMapped);
                        }
                        return allowed;
                    }));
            });
            services.AddScoped<IPolicyEvaluator, AnonymousAwarePolicyEvaluator>();
            services.AddHealthChecks();
            services.AddCors(options => options.AddPolicy("Base", builder =>
            {
                builder
                    .AllowCredentials()
                    .WithOrigins("http://note.cloud.localhost:8080", "https://note.lukas-bownik.net", "https://note.cloud.localhost:8443")
                    .WithExposedHeaders("Content-Disposition")
                    .AllowAnyMethod()
                    .AllowAnyHeader();
            }));
            services.AddSwaggerGen(c =>
                {
                    c.SwaggerDoc("note-ask-v1", new OpenApiInfo
                    {
                        Title = "PikaNote NoteAsk",
                        Version = "1.0.0",
                        Description = "Read-only selected-bucket NoteAsk contract."
                    });
                    c.DocInclusionPredicate((document, description) => document != "note-ask-v1"
                        || (description.ActionDescriptor as ControllerActionDescriptor)?.ControllerTypeInfo.AsType() == typeof(NoteAskController));
                    c.OperationFilter<NoteAskOpenApi>();
                    c.SchemaFilter<NoteAskOpenApi>();
                    c.AddSecurityDefinition("UserBearer", new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.Http,
                        Scheme = "bearer",
                        Description = "Independently validated interactive access token; Moderator or Administrator required for Ask."
                    });
                    c.AddSecurityDefinition("UserCookie", new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.ApiKey,
                        In = ParameterLocation.Cookie,
                        Name = ".AspNet.Identity",
                        Description = "Existing validated identity cookie. Ask POST also requires a trusted Origin or Referer."
                    });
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
            services.Configure<NoteAskOptions>(Configuration.GetSection("NoteAsk"));
            services.AddSingleton<NoteEvidenceGrantCodec>();
            services.AddSingleton<NoteAskCapacity>();
            services.AddSingleton<IServiceAccessTokenProvider, ServiceAccessTokenProvider>();
            services.AddHttpClient<ICoreNoteReader, CoreNoteReadClient>(client => client.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                .RemoveAllLoggers();
            services.AddHttpClient<NoteAgentExecutionClient>(client => client.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
                .RemoveAllLoggers();
            services.AddHttpClient<IGroundedAnswerClient, GroundedAnswerClient>(client => client.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                .RemoveAllLoggers();
            services.AddSingleton<INoteAskIndex>(provider =>
            {
                var ask = provider.GetRequiredService<IOptions<NoteAskOptions>>().Value;
                ask.Validate();
                return ask.IndexEnabled
                    ? new PostgresNoteAskIndex(provider.GetRequiredService<NpgsqlDataSource>())
                    : new DisabledNoteAskIndex();
            });
            services.AddSingleton<NpgsqlDataSource>(provider =>
                NpgsqlDataSource.Create(provider.GetRequiredService<IOptions<NoteAskOptions>>().Value.PostgresConnectionString!));
            services.AddSingleton<INoteAskExtractor, NoteAskExtractor>();
            services.AddSingleton<INoteRepository>(_ => InitializeCosmosRepositoryAsync().GetAwaiter().GetResult());
            // Lazy and separate from the ordinary Note container; disabled
            // deployments never resolve this ledger or provision its container.
            services.AddSingleton<CosmosClient>(_ => new CosmosClient(Configuration.GetConnectionString("Main")));
            services.AddSingleton<IConfirmedNoteLedger>(provider =>
            {
                var client = provider.GetRequiredService<CosmosClient>();
                var databaseName = Configuration["DatabaseName"];
                var notesName = Configuration["ContainerName"];
                var name = Configuration["ConfirmedNoteCreate:LedgerContainer"] ?? notesName + "-confirmed-actions";
                if (string.IsNullOrWhiteSpace(databaseName) || string.IsNullOrWhiteSpace(notesName) ||
                    string.IsNullOrWhiteSpace(name) || name == notesName)
                    throw new InvalidOperationException("A separate confirmed action ledger container is required.");
                var database = client.GetDatabase(databaseName);
                var result = database.CreateContainerIfNotExistsAsync(name, "/id").GetAwaiter().GetResult();
                if (result.Resource.PartitionKeyPath != "/id" || result.Resource.DefaultTimeToLive is > 0)
                    throw new InvalidOperationException("Confirmed action ledger requires /id and no default expiry.");
                return new CosmosConfirmedNoteLedger(result.Container);
            });
            services.AddSingleton<INoteAskMetadata>(provider => (INoteAskMetadata)provider.GetRequiredService<INoteRepository>());
            services.AddTransient<NoteAskIndexCoordinator>();
            services.AddTransient<NoteAskService>();
            services.AddHttpContextAccessor();
            services.AddSingleton<IChatToolService, ChatToolService>();
            services.AddTransient<BucketRepository>();
            services.AddSingleton<NoteStorageHttpClient>();
            services.AddDataProtection();
            services.AddSingleton<INotes>(serviceProvider =>
                new Notes(serviceProvider.GetRequiredService<INoteRepository>(), new NoteFileRepository(Configuration),
                    serviceProvider.GetRequiredService<IDataProtectionProvider>(), Configuration,
                    serviceProvider.GetRequiredService<INoteAskIndex>(),
                    serviceProvider.GetRequiredService<IServiceScopeFactory>()));
            services.AddSingleton<IBuckets, Buckets>();
            services.AddSingleton<INoteExportAccess>(provider => (INoteExportAccess)provider.GetRequiredService<INotes>());
            services.Configure<PdfExportOptions>(Configuration.GetSection("PdfExport"));
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<IPdfNoteRenderer, PdfNoteRenderer>();
            services.AddSingleton<PdfArtifactStore>();
            services.AddSingleton<IPdfCoreStorage, PdfCoreStorage>();
            services.AddSingleton<IPdfNoteAttachmentWriter, PdfNoteAttachmentWriter>();
            services.AddSingleton<PdfExportService>();
            services.AddScoped<PdfExportRequestAuthorization>();
            services.AddScoped<PdfExportOperations>();
            services.AddHostedService<PdfExportCleanupService>();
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
            app.UseConfigureNotesStorageHttpClient();
            if (env.IsDevelopment())
                app.UseDeveloperExceptionPage();
            app.UseRouting();
            app.UseCors("Base");
            app.UseMiddleware<NoteAskErrors>();
            app.UseOiddictAuthenticationCookieSupport();
            app.UseMiddleware<NoteEvidenceDelegationMiddleware>();
            app.UseAuthentication();
            app.UseMiddleware<ValidatedUserAuthenticationMiddleware>();

            app.UseSwagger();
            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint("/swagger/v1/swagger.json", "PikaNote API");
                c.SwaggerEndpoint("/swagger/note-ask-v1/swagger.json", "NoteAsk v1");
            });
            //app.UseHttpsRedirection();
            app.UseAuthorization();
            app.UseWhen(context =>
            {
                var controller = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()
                    ?.ControllerTypeInfo.AsType();
                return controller == typeof(NotesController) || controller == typeof(AttachmentController)
                    || controller == typeof(PdfExportController);
            }, branch => branch.UseMiddleware<NoteFileStorageSecurity>());
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
                endpoints.MapHealthChecks("/health");
            });
        }

        private async Task<NoteRepository> InitializeCosmosRepositoryAsync()
        {
            var client = new CosmosClient(Configuration.GetConnectionString("Main"));
            var databaseName = this.Configuration["DatabaseName"];
            var containerName = this.Configuration["ContainerName"];
            var noteRepository = new NoteRepository(client, databaseName, containerName);
            var database = await client.CreateDatabaseIfNotExistsAsync(databaseName);
            await database.Database.CreateContainerIfNotExistsAsync(containerName, "/id");
            return noteRepository;
        }
    }
}
