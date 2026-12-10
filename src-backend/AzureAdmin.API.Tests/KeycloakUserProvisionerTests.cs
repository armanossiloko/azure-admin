using System.Security.Claims;
using AzureAdmin.API.Configuration;
using AzureAdmin.API.Data;
using AzureAdmin.API.Models;
using AzureAdmin.API.Services.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AzureAdmin.API.Tests;

public sealed class KeycloakUserProvisionerTests : IDisposable
{
    private const string Email = "owner@example.com";

    private readonly ServiceProvider _services;
    private readonly IServiceScope _scope;
    private readonly UserManager<ApplicationUser> _users;

    public KeycloakUserProvisionerTests()
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(database));
        services.AddIdentityCore<ApplicationUser>(o => o.User.RequireUniqueEmail = true)
            .AddEntityFrameworkStores<ApplicationDbContext>();

        _services = services.BuildServiceProvider();
        _scope = _services.CreateScope();
        _users = _scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    }

    public void Dispose()
    {
        _scope.Dispose();
        _services.Dispose();
    }

    [Fact]
    public async Task First_login_creates_a_user_even_when_the_email_is_not_verified()
    {
        var user = await Provisioner().GetOrCreateAsync(Login("sub-1", Email, verified: false));

        Assert.Equal(Email, user.Email);
        Assert.Equal(user.Id, (await LinkedUser("sub-1"))?.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Another_subject_cannot_take_over_a_user_with_an_unverified_email(bool? verified)
    {
        var owner = await Provisioner().GetOrCreateAsync(Login("owner", Email, verified: true));

        await Assert.ThrowsAsync<UnverifiedEmailException>(
            () => Provisioner().GetOrCreateAsync(Login("attacker", Email, verified)));

        Assert.Null(await LinkedUser("attacker"));
        Assert.Equal(owner.Id, (await LinkedUser("owner"))?.Id);
    }

    [Fact]
    public async Task A_changed_subject_with_a_verified_email_keeps_its_user()
    {
        var before = await Provisioner().GetOrCreateAsync(Login("old-sub", Email, verified: true));
        var after = await Provisioner().GetOrCreateAsync(Login("new-sub", Email, verified: true));

        Assert.Equal(before.Id, after.Id);
        Assert.Null(await LinkedUser("old-sub"));
        Assert.Equal(before.Id, (await LinkedUser("new-sub"))?.Id);
    }

    [Fact]
    public async Task An_interrupted_first_login_is_completed_without_a_verified_email()
    {
        var created = new ApplicationUser { Id = Guid.NewGuid(), UserName = "sub-1", Email = Email };
        Assert.True((await _users.CreateAsync(created)).Succeeded);

        var user = await Provisioner().GetOrCreateAsync(Login("sub-1", Email, verified: false));

        Assert.Equal(created.Id, user.Id);
        Assert.Equal(created.Id, (await LinkedUser("sub-1"))?.Id);
    }

    [Fact]
    public async Task A_linked_user_signs_in_without_a_verified_email()
    {
        var first = await Provisioner().GetOrCreateAsync(Login("sub-1", Email, verified: true));
        var second = await Provisioner().GetOrCreateAsync(Login("sub-1", Email, verified: false));

        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task Unverified_linking_can_be_allowed_explicitly()
    {
        var before = await Provisioner().GetOrCreateAsync(Login("old-sub", Email, verified: true));
        var after = await Provisioner(allowUnverified: true).GetOrCreateAsync(Login("new-sub", Email, verified: false));

        Assert.Equal(before.Id, after.Id);
    }

    private KeycloakUserProvisioner Provisioner(bool allowUnverified = false) => new(
        _users,
        Options.Create(new KeycloakOptions
        {
            Authority = "https://auth.example.com/realms/test",
            ClientId = "azure-admin",
            ClientSecret = "secret",
            AllowUnverifiedEmailLinking = allowUnverified,
        }),
        NullLogger<KeycloakUserProvisioner>.Instance);

    private Task<ApplicationUser?> LinkedUser(string sub) =>
        _users.FindByLoginAsync(KeycloakUserProvisioner.LoginProvider, sub);

    private static ClaimsPrincipal Login(string sub, string email, bool? verified)
    {
        var claims = new List<Claim> { new("sub", sub), new("email", email), new("name", "Test User") };
        if (verified is { } value)
            claims.Add(new Claim("email_verified", value ? "true" : "false"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "oidc"));
    }
}
