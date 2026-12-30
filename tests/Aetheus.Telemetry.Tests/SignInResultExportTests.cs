// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Telemetry.Tests;

/// <summary>TEL-141: a reader of the metrics must not learn whether a right password or code was among refused ones.
/// A real <see cref="UserManager{TUser}"/> and <see cref="SignInManager{TUser}"/> over an in-memory store; the sign-in
/// routes answer the same whatever the result, so only the instruments can tell the two bursts apart.</summary>
[Collection(TelemetryEnvironmentCollection.Name)]
public sealed class SignInResultExportTests : IDisposable
{
    private const string Password = "Right-Passw0rd!";
    private const string Code = "424242";

    private readonly string? _enabled = Environment.GetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED");
    private readonly string? _performance = Environment.GetEnvironmentVariable("AETHEUS_TELEMETRY_PERFORMANCE_ENABLED");

    public SignInResultExportTests()
    {
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED", null);
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_PERFORMANCE_ENABLED", null);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ARightPasswordOrCodeInARefusedBurst_ChangesNothingInTheMetrics(bool performance, bool twoFactor)
    {
        var refused = await BurstAsync(performance, twoFactor, "wrong", "000000");
        var oneRight = await BurstAsync(performance, twoFactor, Password, Code);

        TestContext.Current.TestOutputHelper!.WriteLine("refused only:\n" + string.Join('\n', refused));
        TestContext.Current.TestOutputHelper!.WriteLine("one right:\n" + string.Join('\n', oneRight));
        Assert.DoesNotContain(oneRight, series => series.Contains("check_password_attempts", StringComparison.Ordinal));
        Assert.Equal(refused, oneRight);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED", _enabled);
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_PERFORMANCE_ENABLED", _performance);
    }

    /// <summary>Four refused attempts then <paramref name="password"/> and <paramref name="code"/>; returns every
    /// ASP.NET Core series that left, with its count, connections and memory pools apart.</summary>
    private static async Task<List<string>> BurstAsync(bool performance, bool twoFactor, string password, string code)
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await ExportHost.StartAsync(performance, logs: false, AddIdentity, Map);
        (await host.Client.PostAsync($"/register?twoFactor={twoFactor}", null, token)).EnsureSuccessStatusCode();
        foreach (var attempt in new[] { "wrong", "wrong", "wrong", "wrong", password })
        {
            (await host.Client.PostAsync($"/check?password={Uri.EscapeDataString(attempt)}", null, token)).EnsureSuccessStatusCode();
            (await host.Client.PostAsync($"/sign-in?password={Uri.EscapeDataString(attempt)}", null, token)).EnsureSuccessStatusCode();
        }
        foreach (var attempt in new[] { "000000", "000000", code })
            (await host.Client.PostAsync($"/code?code={attempt}", null, token)).EnsureSuccessStatusCode();

        var points = host.Sent().Points;
        // The instruments were listened to: what is missing below was held back, not absent.
        Assert.Contains(points, point => point.Metric == "aspnetcore.identity.user.create.duration");
        return points
            .Where(point => point.Meter.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal)
                            && point.Meter is not ("Microsoft.AspNetCore.Server.Kestrel" or "Microsoft.AspNetCore.MemoryPool"))
            .Select(point => $"{point.Metric} [{string.Join(' ', point.Attributes.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}"))}] x{(point.Metric == "http.server.active_requests" ? 0 : point.Count)}")
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static void AddIdentity(IServiceCollection services)
    {
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddHttpContextAccessor();
        services.AddSingleton<IUserStore<User>, Store>();
        services.AddAuthentication(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ExternalScheme)
            .AddCookie(IdentityConstants.TwoFactorUserIdScheme)
            .AddCookie(IdentityConstants.TwoFactorRememberMeScheme);
        services.AddIdentityCore<User>(options => options.Lockout.MaxFailedAccessAttempts = 100)
            .AddSignInManager()
            .AddTokenProvider<FixedCodeProvider>("Fixed");
    }

    private static void Map(WebApplication application)
    {
        application.MapPost("/register", async (bool twoFactor, UserManager<User> users) =>
        {
            var user = new User { UserName = "someone", TwoFactorEnabled = twoFactor };
            Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            return Results.Ok();
        });
        application.MapPost("/check", async (string password, UserManager<User> users) =>
        {
            await users.CheckPasswordAsync((await users.FindByNameAsync("someone"))!, password);
            return Results.Ok();
        });
        application.MapPost("/sign-in", async (string password, SignInManager<User> signIn) =>
        {
            await signIn.PasswordSignInAsync("someone", password, isPersistent: false, lockoutOnFailure: true);
            return Results.Ok();
        });
        application.MapPost("/code", async (string code, UserManager<User> users) =>
        {
            var user = (await users.FindByNameAsync("someone"))!;
            if (await users.VerifyTwoFactorTokenAsync(user, "Fixed", code))
                await users.GenerateTwoFactorTokenAsync(user, "Fixed");
            return Results.Ok();
        });
    }

    private sealed class User
    {
        public string Id { get; } = Guid.NewGuid().ToString();
        public string? UserName { get; set; }
        public string? NormalizedUserName { get; set; }
        public string? PasswordHash { get; set; }
        public bool TwoFactorEnabled { get; set; }
        public int Failures { get; set; }
    }

    private sealed class FixedCodeProvider : IUserTwoFactorTokenProvider<User>
    {
        public Task<string> GenerateAsync(string purpose, UserManager<User> manager, User user) => Task.FromResult(Code);
        public Task<bool> ValidateAsync(string purpose, string token, UserManager<User> manager, User user) => Task.FromResult(token == Code);
        public Task<bool> CanGenerateTwoFactorTokenAsync(UserManager<User> manager, User user) => Task.FromResult(true);
    }

    private sealed class Store : IUserPasswordStore<User>, IUserTwoFactorStore<User>, IUserLockoutStore<User>
    {
        private readonly ConcurrentDictionary<string, User> _users = new();

        public Task<IdentityResult> CreateAsync(User user, CancellationToken cancellationToken)
        {
            _users[user.Id] = user;
            return Task.FromResult(IdentityResult.Success);
        }

        public Task<IdentityResult> UpdateAsync(User user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
        public Task<IdentityResult> DeleteAsync(User user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
        public Task<User?> FindByIdAsync(string userId, CancellationToken cancellationToken) => Task.FromResult(_users.GetValueOrDefault(userId));
        public Task<User?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) =>
            Task.FromResult(_users.Values.FirstOrDefault(user => user.NormalizedUserName == normalizedUserName));
        public Task<string> GetUserIdAsync(User user, CancellationToken cancellationToken) => Task.FromResult(user.Id);
        public Task<string?> GetUserNameAsync(User user, CancellationToken cancellationToken) => Task.FromResult(user.UserName);
        public Task SetUserNameAsync(User user, string? userName, CancellationToken cancellationToken) { user.UserName = userName; return Task.CompletedTask; }
        public Task<string?> GetNormalizedUserNameAsync(User user, CancellationToken cancellationToken) => Task.FromResult(user.NormalizedUserName);
        public Task SetNormalizedUserNameAsync(User user, string? normalizedName, CancellationToken cancellationToken) { user.NormalizedUserName = normalizedName; return Task.CompletedTask; }
        public Task SetPasswordHashAsync(User user, string? passwordHash, CancellationToken cancellationToken) { user.PasswordHash = passwordHash; return Task.CompletedTask; }
        public Task<string?> GetPasswordHashAsync(User user, CancellationToken cancellationToken) => Task.FromResult(user.PasswordHash);
        public Task<bool> HasPasswordAsync(User user, CancellationToken cancellationToken) => Task.FromResult(user.PasswordHash is not null);
        public Task SetTwoFactorEnabledAsync(User user, bool enabled, CancellationToken cancellationToken) { user.TwoFactorEnabled = enabled; return Task.CompletedTask; }
        public Task<bool> GetTwoFactorEnabledAsync(User user, CancellationToken cancellationToken) => Task.FromResult(user.TwoFactorEnabled);
        public Task<DateTimeOffset?> GetLockoutEndDateAsync(User user, CancellationToken cancellationToken) => Task.FromResult<DateTimeOffset?>(null);
        public Task SetLockoutEndDateAsync(User user, DateTimeOffset? lockoutEnd, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<int> IncrementAccessFailedCountAsync(User user, CancellationToken cancellationToken) => Task.FromResult(++user.Failures);
        public Task ResetAccessFailedCountAsync(User user, CancellationToken cancellationToken) { user.Failures = 0; return Task.CompletedTask; }
        public Task<int> GetAccessFailedCountAsync(User user, CancellationToken cancellationToken) => Task.FromResult(user.Failures);
        public Task<bool> GetLockoutEnabledAsync(User user, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task SetLockoutEnabledAsync(User user, bool enabled, CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose()
        {
        }
    }
}
