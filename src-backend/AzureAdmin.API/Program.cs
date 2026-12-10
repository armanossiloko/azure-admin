using System.Security.Claims;
using AzureAdmin.API.Configuration;
using AzureAdmin.API.Data;
using AzureAdmin.API.DependencyInjection;
using AzureAdmin.API.Infrastructure;
using AzureAdmin.API.Models;
using AzureAdmin.API.Services.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddApiControllers();

// Uncaught exceptions and automatic model-validation failures both become JSON problem details
// carrying a top-level "message" (the error shape the SPA already reads).
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = ctx =>
    {
        if (!ctx.ProblemDetails.Extensions.ContainsKey("message"))
            ctx.ProblemDetails.Extensions["message"] = ctx.ProblemDetails.Detail ?? ctx.ProblemDetails.Title ?? "Request failed.";
    };
});
builder.Services.AddExceptionHandler<ApiExceptionHandler>();

// The OpenAPI document is the contract for the generated Angular client (openapi/ at the repo root,
// written on every build). Operation ids become the client method names, so they must be stable and
// unique: "<Controller>_<Action>".
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.OpenApiInfo
    {
        Title = "Azure Admin API",
        Version = "v1",
        Description = "Release control for Azure DevOps: teams, repositories, promotion pull requests, and settings."
    });
    options.CustomOperationIds(api =>
        api.ActionDescriptor is ControllerActionDescriptor action
            ? $"{action.ControllerName}_{action.ActionName}"
            : null);
    options.SupportNonNullableReferenceTypes();
    options.UseAllOfToExtendReferenceSchemas();
    options.SchemaFilter<RequireNonNullablePropertiesSchemaFilter>();
    options.OperationFilter<JsonOnlyRequestBodyOperationFilter>();
});

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy
            .WithOrigins("http://localhost:4200")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials());
});

builder.Services.AddDbContext<ApplicationDbContext>((serviceProvider, options) =>
{
    var pg = serviceProvider.GetRequiredService<IOptions<PostgresOptions>>().Value;
    options.UseNpgsql(pg.ToConnectionString());
});

builder.Services.AddDataProtection()
    .PersistKeysToDbContext<ApplicationDbContext>()
    .SetApplicationName("AzureAdmin.API");

// Identity Core — user store only; no password-based sign-in, no auth schemes.
builder.Services
    .AddIdentityCore<ApplicationUser>(options =>
    {
        options.User.RequireUniqueEmail = true;
    })
    .AddEntityFrameworkStores<ApplicationDbContext>();

// Read Keycloak options once for auth configuration.
var keycloak = builder.Configuration
    .GetSection(KeycloakOptions.SectionName)
    .Get<KeycloakOptions>()
    ?? throw new InvalidOperationException($"Missing '{KeycloakOptions.SectionName}' configuration section.");

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
    })
    .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
    {
        options.Cookie.Name = "AzureAdmin.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    })
    .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
    {
        options.Authority = keycloak.Authority;
        options.ClientId = keycloak.ClientId;
        options.ClientSecret = keycloak.ClientSecret;
        options.ResponseType = "code"; // PKCE authorization code flow
        options.RequireHttpsMetadata = keycloak.RequireHttpsMetadata;
        options.CallbackPath = keycloak.CallbackPath;
        options.SignedOutCallbackPath = keycloak.SignedOutCallbackPath;
        options.MapInboundClaims = false; // Keep OIDC claim names as-is (sub, email, name, ...)
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = true;
        options.Scope.Add("openid");
        options.Scope.Add("profile");
        options.Scope.Add("email");

        options.Events.OnTokenValidated = async ctx =>
        {
            var principal = ctx.Principal
                ?? throw new InvalidOperationException("OIDC token validated but Principal is null.");

            ApplicationUser user;
            try
            {
                user = await ctx.HttpContext.RequestServices
                    .GetRequiredService<KeycloakUserProvisioner>()
                    .GetOrCreateAsync(principal);
            }
            catch (UnverifiedEmailException ex)
            {
                ctx.HandleResponse();
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync(ex.Message);
                return;
            }

            // Replace the principal with a minimal, stable set of local claims.
            // The cookie stores only these; no Keycloak tokens are persisted.
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Email, user.Email ?? ""),
                new Claim("displayName", user.DisplayName ?? ""),
            };
            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            ctx.Principal = new ClaimsPrincipal(identity);
            ctx.Properties!.IsPersistent = true;
        };
    });

builder.Services.AddAuthorization();

builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient();
builder.Services.AddApplicationServices(builder.Configuration);

var app = builder.Build();

// Build-time contract export (see OpenApiExport): write the OpenAPI document and exit without starting.
if (OpenApiExport.IsRequested(args))
    return await OpenApiExport.RunAsync(args, app);

app.UseExceptionHandler();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    db.Database.Migrate();
}

// /health is served only on its own cluster-internal port (bound via ASPNETCORE_HTTP_PORTS in the
// Dockerfile), and the app only on the other port(s), so health details never appear behind the ingress.
// Matches on the local port, not the Host header, which a client could fake.
var healthPort = builder.Configuration.GetValue("Health:Port", 8081);
app.Use(async (context, next) =>
{
    var onHealthPort = context.Connection.LocalPort == healthPort;
    var isHealthPath = context.Request.Path.StartsWithSegments("/health");
    if (onHealthPort != isHealthPath)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next();
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Avoid redirecting proxied HTTP to HTTPS; static file serving is same-origin in production.
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

// Serve the Angular PWA build from wwwroot/.
app.UseStaticFiles();

app.UseCors();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.MapHealthChecks("/health");

// Unknown GET/HEAD /api paths 404 instead of index.html. Restricted to GET/HEAD so a wrong method
// on a real API route still returns 405 rather than 404.
app.MapMethods("/api/{**slug}", [HttpMethods.Get, HttpMethods.Head], () => Results.NotFound())
    .ExcludeFromDescription();

// All non-API routes fall back to index.html so Angular handles client-side routing.
app.MapFallbackToFile("index.html");

app.Run();
return 0;
