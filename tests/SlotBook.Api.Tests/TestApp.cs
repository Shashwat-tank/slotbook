using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using SlotBook.Api.Auth;
using SlotBook.Api.Data;
using SlotBook.Api.Notifications;

namespace SlotBook.Api.Tests;

/// <summary>
/// Boots the real API against a real, throwaway Postgres database (the double-booking guarantee
/// lives in Postgres, so an in-memory fake would test nothing). Background workers are off; tests
/// run the jobs directly and control time with a fake clock.
/// </summary>
public sealed class TestApp : WebApplicationFactory<Program>, IAsyncLifetime
{
    // Monday 2030-01-07 08:00 UTC. The test business runs in UTC to keep the maths obvious.
    public static readonly DateTimeOffset Start = new(2030, 1, 7, 8, 0, 0, TimeSpan.Zero);

    public TestClock Clock { get; } = new(Start);
    public FakeEmailSender Emails { get; } = new();
    private readonly string _db = $"slotbook_test_{Guid.NewGuid():N}";
    private string _server = "";

    public string ConnectionString => new NpgsqlConnectionStringBuilder(_server) { Database = _db }.ConnectionString;

    public async Task InitializeAsync()
    {
        _server = Environment.GetEnvironmentVariable("TEST_DATABASE_URL")
                  ?? "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=postgres";
        await using var conn = new NpgsqlConnection(_server);
        await conn.OpenAsync();
        await new NpgsqlCommand($"CREATE DATABASE {_db}", conn).ExecuteNonQueryAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Default", ConnectionString);
        builder.UseSetting("Jwt:Key", "test-signing-key-0123456789abcdef0123456789");
        builder.UseSetting("Workers:Enabled", "false");
        builder.UseSetting("Seed:Demo", "false");
        builder.UseSetting("RateLimits:AuthPerMinute", "10000");
        builder.UseSetting("RateLimits:WritesPerMinute", "10000");
        builder.UseSetting("Booking:TimeZone", "UTC");
        builder.UseSetting("Booking:SlotStepMinutes", "30");
        builder.UseSetting("Booking:MinNoticeMinutes", "60");
        builder.UseSetting("Booking:MaxDaysAhead", "30");
        builder.UseSetting("Booking:CancellationCutoffHours", "12");
        builder.UseSetting("Booking:WaitlistOfferMinutes", "30");
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(Clock);
            s.RemoveAll<IEmailSender>();
            s.AddSingleton<IEmailSender>(Emails);
        });
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var conn = new NpgsqlConnection(_server);
        await conn.OpenAsync();
        await new NpgsqlCommand($"DROP DATABASE IF EXISTS {_db} WITH (FORCE)", conn).ExecuteNonQueryAsync();
    }

    /// <summary>Empties every table and loads the standard fixture.</summary>
    public async Task<Seed> ResetAsync()
    {
        _ = Server; // make sure the host (and its migrations) have run
        Clock.SetUtcNow(Start);
        Emails.Reset();
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE notifications, waitlist, bookings, time_off, working_hours, staff_services, staff, services, users RESTART IDENTITY CASCADE");
        return await Seed.CreateAsync(db, scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>(), Start.UtcDateTime);
    }

    public HttpClient ClientFor(User? user)
    {
        var http = CreateClient();
        if (user is not null)
        {
            var token = Services.GetRequiredService<TokenService>().Issue(user).Token;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return http;
    }

    public async Task<T> RunAsync<T>(Func<IServiceProvider, Task<T>> job)
    {
        await using var scope = Services.CreateAsyncScope();
        return await job(scope.ServiceProvider);
    }
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<TestApp>
{
    public const string Name = "api";
}

/// <summary>Two staff (Ana, Ben) working Mon-Fri 09:00-12:00 UTC, a 60 minute "Cut" both offer, and four users.</summary>
public sealed class Seed
{
    public required User Admin, Client1, Client2, Client3, AnaUser, BenUser;
    public required StaffMember Ana, Ben;
    public required Service Cut, Long;

    public static readonly DateTime Monday9 = new(2030, 1, 7, 9, 0, 0, DateTimeKind.Utc);
    public static DateTime At(int day, int hour, int minute = 0) => new(2030, 1, day, hour, minute, 0, DateTimeKind.Utc);

    public static async Task<Seed> CreateAsync(AppDbContext db, IPasswordHasher<User> hasher, DateTime now)
    {
        User U(string name, UserRole role)
        {
            var u = new User { Email = $"{name.ToLowerInvariant()}@test.dev", Name = name, Role = role, CreatedAt = now };
            u.PasswordHash = hasher.HashPassword(u, "password123");
            return u;
        }
        static List<WorkingHours> Hours() => Enumerable.Range(1, 5)
            .Select(d => new WorkingHours { Day = (DayOfWeek)d, Start = new(9, 0), End = new(12, 0) }).ToList();

        var cut = new Service { Name = "Cut", DurationMinutes = 60, BufferMinutes = 0, PriceCents = 5000 };
        var lng = new Service { Name = "Long", DurationMinutes = 90, BufferMinutes = 30, PriceCents = 9000 };
        var s = new Seed
        {
            Admin = U("Admin", UserRole.Admin), Client1 = U("Client1", UserRole.Client), Client2 = U("Client2", UserRole.Client),
            Client3 = U("Client3", UserRole.Client), AnaUser = U("Ana", UserRole.Staff), BenUser = U("Ben", UserRole.Staff),
            Cut = cut, Long = lng,
            Ana = null!, Ben = null!,
        };
        s.Ana = new StaffMember { User = s.AnaUser, DisplayName = "Ana", Services = [cut, lng], Hours = Hours() };
        s.Ben = new StaffMember { User = s.BenUser, DisplayName = "Ben", Services = [cut], Hours = Hours() };
        db.AddRange(s.Admin, s.Client1, s.Client2, s.Client3, s.Ana, s.Ben);
        await db.SaveChangesAsync();
        return s;
    }
}

public sealed class FakeEmailSender : IEmailSender
{
    private readonly List<(string To, string Subject)> _sent = [];
    public int FailuresLeft { get; set; }
    public IReadOnlyList<(string To, string Subject)> Sent { get { lock (_sent) return [.. _sent]; } }

    public Task SendAsync(string to, string subject, string body, CancellationToken ct)
    {
        lock (_sent)
        {
            if (FailuresLeft > 0) { FailuresLeft--; throw new InvalidOperationException("SMTP is down"); }
            _sent.Add((to, subject));
        }
        return Task.CompletedTask;
    }

    public void Reset() { lock (_sent) { _sent.Clear(); FailuresLeft = 0; } }
}

public static class HttpExtensions
{
    public static async Task<T> ReadAsync<T>(this HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<T>())!;
}

/// <summary>A clock tests can move freely, backwards included (FakeTimeProvider only goes forward).</summary>
public sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void SetUtcNow(DateTimeOffset value) => _now = value;
    public void Advance(TimeSpan by) => _now += by;
}
