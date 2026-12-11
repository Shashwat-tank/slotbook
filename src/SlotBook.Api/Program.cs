using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Scalar.AspNetCore;
using SlotBook.Api.Auth;
using SlotBook.Api.Bookings;
using SlotBook.Api.Data;
using SlotBook.Api.Endpoints;
using SlotBook.Api.Infrastructure;
using SlotBook.Api.Notifications;
using SlotBook.Api.Waitlist;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---- Options ----
builder.Services.AddOptions<BookingOptions>().Bind(config.GetSection(BookingOptions.Section)).ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<JwtOptions>().Bind(config.GetSection(JwtOptions.Section)).ValidateDataAnnotations().ValidateOnStart();
builder.Services.Configure<SmtpOptions>(config.GetSection(SmtpOptions.Section));
builder.Services.AddSingleton(TimeProvider.System);

// ---- Database ----
// DATABASE_URL (postgres://...) wins so the app runs as-is on Render/Neon/Heroku-style hosts.
var connectionString = ConnectionStrings.Normalize(
    config["DATABASE_URL"] ?? config.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Set ConnectionStrings:Default or DATABASE_URL."));
builder.Services.AddScoped<OutboxInterceptor>();
builder.Services.AddDbContext<AppDbContext>((sp, o) => o
    .UseNpgsql(connectionString)
    .UseSnakeCaseNamingConvention()
    .AddInterceptors(sp.GetRequiredService<OutboxInterceptor>()));

// ---- Auth ----
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtOptions>, TimeProvider>((o, jwt, clock) =>
    {
        o.MapInboundClaims = false; // keep "sub" and "role" as issued
        o.TimeProvider = clock;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Value.Issuer,
            ValidAudience = jwt.Value.Audience,
            IssuerSigningKey = jwt.Value.SigningKey,
            NameClaimType = "name",
            RoleClaimType = "role",
            ClockSkew = TimeSpan.FromMinutes(1),
            LifetimeValidator = (notBefore, expires, _, _) =>
            {
                var now = clock.GetUtcNow().UtcDateTime;
                return (notBefore is null || notBefore <= now.AddMinutes(1)) && (expires is null || expires > now.AddMinutes(-1));
            },
        };
    });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(Policies.Staff, p => p.RequireRole(nameof(UserRole.Staff), nameof(UserRole.Admin)))
    .AddPolicy(Policies.Admin, p => p.RequireRole(nameof(UserRole.Admin)));
builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddSingleton<TokenService>();

// ---- Rate limiting: per client IP ----
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    static string Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    o.AddPolicy("auth", h => RateLimitPartition.GetFixedWindowLimiter(Ip(h),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = config.GetValue("RateLimits:AuthPerMinute", 20), Window = TimeSpan.FromMinutes(1) }));
    o.AddPolicy("writes", h => RateLimitPartition.GetFixedWindowLimiter(Ip(h),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = config.GetValue("RateLimits:WritesPerMinute", 60), Window = TimeSpan.FromMinutes(1) }));
});

// ---- App services ----
builder.Services.AddScoped<ScheduleService>();
builder.Services.AddScoped<BookingService>();
builder.Services.AddScoped<WaitlistService>();
builder.Services.AddScoped<Outbox>();
builder.Services.AddScoped<NotificationJobs>();
builder.Services.AddScoped<DemoSeeder>();
builder.Services.AddSingleton<NotificationSignal>();
builder.Services.AddSingleton<WaitlistSignal>();
if (!string.IsNullOrEmpty(config["Smtp:Host"]))
    builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
else
    builder.Services.AddSingleton<IEmailSender, LogEmailSender>();

if (config.GetValue("Workers:Enabled", true))
{
    builder.Services.AddHostedService<NotificationDispatcher>();
    builder.Services.AddHostedService<ReminderWorker>();
    builder.Services.AddHostedService<WaitlistWorker>();
}

// ---- HTTP plumbing ----
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
{
    doc.Info.Title = "SlotBook API";
    doc.Info.Description = "Appointment booking with no double-booking, waitlists and reminder emails. " +
                           "Sign in with POST /api/auth/login (demo: client@slotbook.dev / demo1234) and paste the token as a Bearer token.";
    doc.Components ??= new OpenApiComponents();
    doc.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
    doc.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT",
    };
    doc.Security ??= [];
    doc.Security.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", doc)] = [] });
    return Task.CompletedTask;
}));
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database");
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapOpenApi();
app.MapScalarApiReference("/docs", o => o.WithTitle("SlotBook API").AddPreferredSecuritySchemes("Bearer"));
app.MapHealthChecks("/health");

app.MapAuth();
app.MapCatalog();
app.MapBookings();
app.MapStaffSelfService();
app.MapAdmin();

if (config.GetValue("Database:MigrateOnStartup", true))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.MigrateAsync();
    if (config.GetValue("Seed:Demo", false))
        await scope.ServiceProvider.GetRequiredService<DemoSeeder>().SeedAsync();
}

app.Run();

public sealed class DatabaseHealthCheck(AppDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        await db.Database.CanConnectAsync(ct) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Can't reach Postgres");
}

public partial class Program;
