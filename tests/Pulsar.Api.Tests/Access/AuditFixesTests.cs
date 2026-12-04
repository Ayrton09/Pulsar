using System.Net;
using System.Net.Http.Json;
using System.Text;
using Pulsar.Api.Access;
using Pulsar.Api.Auth;
using Pulsar.Api.Tests.Infrastructure;
using Pulsar.Domain.Access;

namespace Pulsar.Api.Tests.Access;

/// <summary>What the audit of 1.1.4 found in the users' and roles' API, kept fixed.</summary>
public sealed class AuditFixesTests(PulsarApiFactory factory) : IClassFixture<PulsarApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A body that left a yes-or-no out was read as "no": a script that only meant to rename a disabled user enabled it
    /// again, and an empty body took a role's two-factor requirement away.
    /// </summary>
    [DatabaseFact]
    public async Task ABodyThatLeavesAYesOrNoOutIsRefusedNotReadAsNo()
    {
        var scenario = await AccessScenario.CreateAsync(factory);
        using var admin = scenario.Admin;
        var user = await scenario.CreateUserAsync("audit-disabled");
        using (var disabled = await admin.PutAsync($"/api/v1/users/{user.Id}", new UpdateUserRequest(null, null, IsDisabled: true)))
        {
            await AccessScenario.EnsureSuccessAsync(disabled);
        }

        using (var renamed = await PutJsonAsync(admin, $"/api/v1/users/{user.Id}", """{"displayName":"Renamed","email":null}"""))
        {
            Assert.Equal(HttpStatusCode.BadRequest, renamed.StatusCode);
        }

        var users = await admin.Http.GetFromJsonAsync<List<UserResponse>>(new Uri("/api/v1/users", UriKind.Relative), AccessScenario.Json, Ct);
        Assert.True(users!.Single(u => u.Id == user.Id).IsDisabled);

        var role = await scenario.CreateRoleAsync("Audit two-factor", Permissions.Audit.View);
        using (var required = await admin.PutAsync($"/api/v1/roles/{role.Id}/two-factor", new SetRoleTwoFactorRequest(true)))
        {
            await AccessScenario.EnsureSuccessAsync(required);
        }

        using (var empty = await PutJsonAsync(admin, $"/api/v1/roles/{role.Id}/two-factor", "{}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        }

        var roles = await admin.Http.GetFromJsonAsync<List<Pulsar.Application.Access.RoleSummary>>(new Uri("/api/v1/roles", UriKind.Relative), AccessScenario.Json, Ct);
        Assert.True(roles!.Single(r => r.Id == role.Id).RequiresTwoFactor);
    }

    /// <summary>
    /// A display name is shown in place of the user name wherever the user is listed: nothing that hides in it or reorders
    /// it, as for the names of servers and keys.
    /// </summary>
    [DatabaseFact]
    public async Task ADisplayNameHoldsNothingInvisible()
    {
        var scenario = await AccessScenario.CreateAsync(factory);
        using var admin = scenario.Admin;
        var user = await scenario.CreateUserAsync("audit-names");
        using var client = await scenario.SignInAsync("audit-names");

        using (var own = await client.PutAsync("/api/v1/auth/profile", new UpdateProfileRequest("Admin‮nimda", null)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, own.StatusCode);
            Assert.Contains("user.display_name_invalid", await own.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using (var byAdmin = await admin.PutAsync($"/api/v1/users/{user.Id}", new UpdateUserRequest("Zero​width", null, IsDisabled: false)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, byAdmin.StatusCode);
        }

        using (var created = await admin.PostAsync("/api/v1/users", new CreateUserRequest("audit-names-2", AccessScenario.Password, "Line\nbreak", null, null)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        }

        using var fine = await client.PutAsync("/api/v1/auth/profile", new UpdateProfileRequest("Ana María דני", null));
        await AccessScenario.EnsureSuccessAsync(fine);
    }

    private static Task<HttpResponseMessage> PutJsonAsync(PanelClient client, string path, string json)
    {
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        return client.Http.PutAsync(new Uri(path, UriKind.Relative), content, Ct);
    }
}

/// <summary>
/// What an audit entry about the panel's own accounts shows (audit of 1.1.4): that it changed and who changed it, for any
/// audit viewer; where the account is and its user name, only for whoever may change it.
/// </summary>
public sealed class AuditDetailsTests
{
    [Theory]
    [InlineData("steam_account.created", """{"name":"Main","userName":"steam-login"}""", """{"name":"Main"}""")]
    [InlineData("database_host.updated", """{"name":"db1","engine":"mysql","host":"10.0.0.5","port":3306,"userName":"root","serverAddress":"db.lan","serverPort":3306,"userHost":"%","requireTls":true,"passwordChanged":false}""",
        """{"name":"db1","engine":"mysql","requireTls":true,"passwordChanged":false}""")]
    [InlineData("backup_storage.deleted", """{"name":"s3","endpoint":"https://s3.example","region":"eu","bucket":"b","prefix":"p","accessKeyId":"AKIA","secretChanged":true}""",
        """{"name":"s3","secretChanged":true}""")]
    public void WhereAnAccountIsStaysWithWhoMayChangeIt(string action, string metadata, string shown)
    {
        Assert.Equal(shown, Pulsar.Application.Audit.AuditQueries.Details(action, metadata, settings: false));
        Assert.Equal(metadata, Pulsar.Application.Audit.AuditQueries.Details(action, metadata, settings: true));
    }

    [Fact]
    public void OtherEntriesAreShownWhole()
    {
        const string Metadata = """{"userName":"dave","host":"x"}""";

        Assert.Equal(Metadata, Pulsar.Application.Audit.AuditQueries.Details("user.created", Metadata, settings: false));
    }
}

/// <summary>What carries a secret never prints it (audit of 1.1.4): a log line or an error message made of the object would hold it.</summary>
public sealed class SecretRecordsTests
{
    [Fact]
    public void RequestsAndAnswersThatCarryASecretDoNotPrintIt()
    {
        var token = new Pulsar.Application.Nodes.CreatedEnrollmentToken(null!, "enroll-secret-value", "fingerprint", "agent.msi");
        var steam = new Pulsar.Application.Servers.SteamAccountDefinition("Main", "steam-login", "steam-secret");
        var storage = new Pulsar.Application.Servers.BackupStorageDefinition("s3", null, "eu", "bucket", null, "AKIA-key-id", "s3-secret", false);
        var host = new Pulsar.Application.Databases.DatabaseHostDefinition("db1", "10.0.0.5", 3306, "root", "db-secret", null, null, null, []);

        foreach (var (text, secrets) in new[]
        {
            (token.ToString(), new[] { "enroll-secret-value" }),
            (steam.ToString(), ["steam-login", "steam-secret"]),
            (storage.ToString(), ["AKIA-key-id", "s3-secret"]),
            (host.ToString(), ["root", "db-secret"]),
        })
        {
            Assert.All(secrets, secret => Assert.DoesNotContain(secret, text, StringComparison.Ordinal));
            Assert.Contains("***", text, StringComparison.Ordinal);
        }
    }
}
