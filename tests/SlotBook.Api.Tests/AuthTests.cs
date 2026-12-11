using System.Net;
using System.Net.Http.Json;
using SlotBook.Api.Endpoints;

namespace SlotBook.Api.Tests;

[Collection(ApiCollection.Name)]
public class AuthTests(TestApp app) : IAsyncLifetime
{
    public async Task InitializeAsync() => await app.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Register_then_login_returns_a_working_token()
    {
        var http = app.CreateClient();
        var reg = await http.PostAsJsonAsync("/api/auth/register", new RegisterRequest("New@Person.dev", "longpassword", "New Person"));
        Assert.Equal(HttpStatusCode.OK, reg.StatusCode);

        var login = await http.PostAsJsonAsync("/api/auth/login", new LoginRequest("new@person.dev", "longpassword"));
        var auth = await login.ReadAsync<AuthResponse>();
        Assert.Equal("Client", auth.User.Role);

        http.DefaultRequestHeaders.Authorization = new("Bearer", auth.Token);
        var me = await http.GetFromJsonAsync<UserDto>("/api/me");
        Assert.Equal("new@person.dev", me!.Email);
    }

    [Fact]
    public async Task Wrong_password_is_401_and_duplicate_email_is_409()
    {
        var http = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await http.PostAsJsonAsync("/api/auth/login", new LoginRequest("client1@test.dev", "nope"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await http.PostAsJsonAsync("/api/auth/register", new RegisterRequest("client1@test.dev", "longpassword", "X"))).StatusCode);
    }

    [Fact]
    public async Task Invalid_registration_returns_validation_problem()
    {
        var res = await app.CreateClient().PostAsJsonAsync("/api/auth/register", new RegisterRequest("not-an-email", "short", ""));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("Email", body);
        Assert.Contains("Password", body);
    }

    [Fact]
    public async Task Roles_are_enforced()
    {
        var seed = await app.ResetAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.ClientFor(null).GetAsync("/api/bookings/mine")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.ClientFor(seed.Client1).GetAsync("/api/admin/notifications")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.ClientFor(seed.AnaUser).GetAsync("/api/admin/notifications")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.ClientFor(seed.Admin).GetAsync("/api/admin/notifications")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.ClientFor(seed.Client1).GetAsync("/api/staff/me/time-off")).StatusCode);
    }
}
