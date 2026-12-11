using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SlotBook.Api.Auth;
using SlotBook.Api.Data;
using SlotBook.Api.Infrastructure;

namespace SlotBook.Api.Endpoints;

public static class AuthEndpoints
{
    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/auth").WithTags("Auth").RequireRateLimiting("auth");

        g.MapPost("/register", async (RegisterRequest req, AppDbContext db, IPasswordHasher<User> hasher, TokenService tokens, TimeProvider clock, CancellationToken ct) =>
        {
            var email = req.Email.Trim().ToLowerInvariant();
            if (await db.Users.AnyAsync(u => u.Email == email, ct))
                throw ApiException.Conflict("An account with that email already exists.");
            var user = new User { Email = email, Name = req.Name.Trim(), Role = UserRole.Client, CreatedAt = clock.GetUtcNow().UtcDateTime };
            user.PasswordHash = hasher.HashPassword(user, req.Password);
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
            var (token, expires) = tokens.Issue(user);
            return Results.Ok(new AuthResponse(token, expires, new UserDto(user.Id, user.Email, user.Name, user.Role.ToString(), null)));
        }).Validate<RegisterRequest>().AllowAnonymous();

        g.MapPost("/login", async (LoginRequest req, AppDbContext db, IPasswordHasher<User> hasher, TokenService tokens, CancellationToken ct) =>
        {
            var email = req.Email.Trim().ToLowerInvariant();
            var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
            if (user is null || hasher.VerifyHashedPassword(user, user.PasswordHash, req.Password) == PasswordVerificationResult.Failed)
                return Results.Problem(statusCode: 401, title: "Wrong email or password.");
            var staffId = await db.Staff.Where(s => s.UserId == user.Id).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
            var (token, expires) = tokens.Issue(user);
            return Results.Ok(new AuthResponse(token, expires, new UserDto(user.Id, user.Email, user.Name, user.Role.ToString(), staffId)));
        }).Validate<LoginRequest>().AllowAnonymous();

        app.MapGet("/api/me", async (HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            var me = CurrentUser.From(http.User);
            var user = await db.Users.FindAsync([me.Id], ct) ?? throw ApiException.NotFound("User");
            var staffId = await db.Staff.Where(s => s.UserId == user.Id).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
            return new UserDto(user.Id, user.Email, user.Name, user.Role.ToString(), staffId);
        }).WithTags("Me").RequireAuthorization();

        // Every email the system has sent you. Handy for the demo, where mail goes to the log.
        app.MapGet("/api/me/notifications", async (HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            var me = CurrentUser.From(http.User);
            return await db.Notifications.AsNoTracking().Where(n => n.UserId == me.Id)
                .OrderByDescending(n => n.Id).Take(50)
                .Select(n => new NotificationDto(n.Id, n.Kind, n.Subject, n.Body, n.CreatedAt, n.SentAt, n.Attempts, n.Failed, null))
                .ToListAsync(ct);
        }).WithTags("Me").RequireAuthorization();
    }
}
