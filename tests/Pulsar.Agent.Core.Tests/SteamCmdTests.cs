using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Pulsar.Agent.Core.Files;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Security;
using Pulsar.Agent.Core.Steam;
using Pulsar.Contracts;

namespace Pulsar.Agent.Core.Tests;

public sealed class SteamCmdOutputTests
{
    [Theory]
    [InlineData(" Update state (0x61) downloading, progress: 9.44 (238319757 / 2524405728)", "downloading", 9.44)]
    [InlineData(" Update state (0x81) verifying update, progress: 100.00 (74000614728 / 74000614728)", "verifying", 100)]
    [InlineData(" Update state (0x101) committing, progress: 50.00 (5 / 10)", "committing", 50)]
    [InlineData(" Update state (0x3) reconfiguring, progress: 0.00 (0 / 0)", "installing", 0)]
    public void ReadsProgressLines(string line, string stage, double percent)
    {
        var progress = Assert.IsType<SteamCmdLine.Progress>(SteamCmdOutput.Parse(line));

        Assert.Equal(stage, progress.Stage);
        Assert.Equal(percent, progress.Percent, 2);
    }

    [Fact]
    public void ReadsResultsAndIgnoresTranslatedChatter()
    {
        Assert.IsType<SteamCmdLine.Success>(SteamCmdOutput.Parse("Success! App '730' fully installed."));
        Assert.IsType<SteamCmdLine.Success>(SteamCmdOutput.Parse("Success! App '232330' already up to date."));
        Assert.Equal("ERROR! Failed to install app '232330' (Missing configuration)",
            Assert.IsType<SteamCmdLine.Failure>(SteamCmdOutput.Parse("ERROR! Failed to install app '232330' (Missing configuration)")).Message);
        Assert.IsType<SteamCmdLine.Failure>(SteamCmdOutput.Parse("Error! App '730' state is 0x202 after update job."));
        Assert.IsType<SteamCmdLine.SelfUpdate>(SteamCmdOutput.Parse("[  0%] Buscando actualizaciones disponibles..."));
        Assert.IsType<SteamCmdLine.SelfUpdate>(SteamCmdOutput.Parse("[----] Verificando instalación..."));
        Assert.Null(SteamCmdOutput.Parse("Connecting anonymously to Steam Public...OK"));
        Assert.Null(SteamCmdOutput.Parse("Esperando la información del usuario...OK"));
    }

    [Theory]
    [InlineData("ERROR! Failed to install app '232330' (Missing configuration)", "steamcmd.failed", true)]
    [InlineData("ERROR! Timed out waiting for AppInfo update.", "steamcmd.failed", true)]
    [InlineData("ERROR! Failed to install app '730' (Disk write failure)", "steamcmd.disk", false)]
    [InlineData("Error! App '730' state is 0x202 after update job.", "steamcmd.disk", false)]
    [InlineData("ERROR! Failed to install app '730' (No subscription)", "steamcmd.app_unavailable", false)]
    [InlineData(null, "steamcmd.failed", true)]
    public void ClassifiesFailures(string? error, string code, bool retry)
    {
        Assert.Equal((code, retry), SteamCmdOutput.Classify(error));
    }

    [Theory]
    [InlineData("Login Failure: Invalid Password", "steamcmd.login_failed")]
    [InlineData("Logging in user 'servers' [U:1:1234] to Steam Public...FAILED (Invalid Password)", "steamcmd.login_failed")]
    [InlineData("FAILED with result code 5", "steamcmd.login_failed")]
    [InlineData("Login Failure: Invalid Login Auth Code", "steamcmd.guard_required")]
    [InlineData("FAILED (Two-factor code mismatch)", "steamcmd.guard_required")]
    [InlineData("FAILED with result code 63", "steamcmd.guard_required")]
    [InlineData("Steam asked for a Steam Guard code.", "steamcmd.guard_required")]
    [InlineData("FAILED (Rate Limit Exceeded)", "steamcmd.rate_limited")]
    [InlineData("FAILED with result code 84", "steamcmd.rate_limited")]
    // A beta branch's password is not a login.
    [InlineData("ERROR! Failed to install app '232330' (Invalid Password)", "steamcmd.app_unavailable")]
    public void LoginFailuresAreNotRetried(string error, string code)
    {
        Assert.Equal((code, false), SteamCmdOutput.Classify(error));
    }

    [Fact]
    public void LoginLinesAndGuardPromptsAreRead()
    {
        Assert.IsType<SteamCmdLine.Failure>(SteamCmdOutput.Parse("Login Failure: Invalid Password"));
        Assert.IsType<SteamCmdLine.Failure>(SteamCmdOutput.Parse("Logging in user 'servers' to Steam Public...FAILED (Rate Limit Exceeded)"));
        Assert.IsType<SteamCmdLine.GuardRequested>(SteamCmdOutput.Parse("Steam Guard code:"));
        Assert.IsType<SteamCmdLine.GuardRequested>(SteamCmdOutput.Parse("Two-factor code:"));
        Assert.Null(SteamCmdOutput.Parse("Logging in user 'servers' [U:1:1234] to Steam Public...OK"));
    }

    [Theory]
    [InlineData("ERROR! Failed to install app '232330' (Missing configuration)", true)]
    [InlineData("Error! App '730' state is 0x202 after update job.", true)]
    [InlineData("ERROR! Timed out waiting for AppInfo update.", true)]
    [InlineData("FAILED (Rate Limit Exceeded)", true)]
    [InlineData("Logging in user 'servers' to Steam Public...FAILED (Expired)", false)]
    [InlineData("Login Failure: Invalid Password", false)]
    [InlineData(null, false)]
    public void OnlyFailuresPastTheLoginLeaveACachedLoginValid(string? error, bool valid)
    {
        Assert.Equal(valid, SteamCmdOutput.LeavesLoginValid(error));
    }

    [Theory]
    [InlineData("Error! App '232330' state is 0x6 after update job.", true)]
    [InlineData("Error! App '232330' state is 0x602 after update job.", false)]
    [InlineData("Error! App '232330' state is 0x202 after update job.", false)]
    [InlineData(null, false)]
    public void OnlyState0x6NeedsAReset(string? error, bool reset)
    {
        Assert.Equal(reset, SteamCmdOutput.NeedsReset(error));
    }
}

public sealed class SteamCmdRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pulsar-steamcmd-runner", Guid.NewGuid().ToString("N"));
    private readonly FakeProcessManager _processes = new();
    private readonly FakeSource _source;
    private readonly List<(string Stage, double? Percent)> _progress = [];
    private readonly SteamLoginStore _logins;

    public SteamCmdRunnerTests()
    {
        Directory.CreateDirectory(_root);
        _source = new FakeSource(Path.Combine(_root, "bootstrapper.exe"));
        _logins = new SteamLoginStore(new AgentPaths(Path.Combine(_root, "agent")), new PlainStateProtector());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task InstallsAndReportsProgress()
    {
        _processes.OnStarted = (process, _) =>
        {
            process.Print("Connecting anonymously to Steam Public...OK\r\n");
            process.Print(" Update state (0x61) downloading, progress: 10.00 (10 / 100)\r\n Update state (0x61) downloading, progress: 10.20 (102 / 1000)\r\n");
            process.Print(" Update state (0x61) downloading, progress: 60.00 (60 / 100)\r\n Update state (0x81) verifying update, progress: 100.00 (100 / 100)\r\n");
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job(), Report, TestContext.Current.CancellationToken);

        Assert.Equal(
        [
            ("queued", null), ("preparing", null), ("downloading", 10), ("downloading", 60), ("verifying", 100),
        ], _progress);
        var spec = Assert.Single(_processes.Specs);
        Assert.Equal(SteamCmdRunner.Executable, spec.Executable);
        Assert.Equal(ConsoleMode.Pty, spec.ConsoleMode);
        Assert.Equal(ProcessIdentity.Account("pulsar_abcd2345"), spec.Identity);
        Assert.Equal("bootstrapper", File.ReadAllText(Path.Combine(_root, "server", ".pulsar", "steamcmd", "steamcmd.exe")));
    }

    [Fact]
    public async Task WhatSteamCmdPrintsGoesToTheServersConsoleWithoutTheAccount()
    {
        // As other panels show an install: line by line, as printed; the account's name, Steam ID and secrets stay out.
        var login = new SteamLogin(Guid.NewGuid(), "Servers", "hunter2-password", "F7K2Q");
        _processes.OnStarted = (process, _) =>
        {
            process.Print("Logging in user 'servers' [U:1:1234567] to Steam Public...OK\r\n");
            process.Print("echo hunter2-password F7K2Q beta-secret\r\n\r\n");
            process.Print(" Update state (0x61) downloading, progress: 10.00 (10 / 100)\r\n");
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();
        var console = new Servers.ServerConsole(new Servers.ConsoleBuffer(TimeProvider.System));

        await runner.RunAsync(Job() with { Login = login, Beta = "staging", BetaPassword = "beta-secret" }, Report, console,
            TestContext.Current.CancellationToken);

        var text = string.Concat(console.Buffer.Read(null, int.MaxValue).Select(e => e.Text));
        Assert.Contains("SteamCMD downloads app 232330 with the panel's Steam account", text, StringComparison.Ordinal);
        Assert.Contains("Logging in user '***' [***] to Steam Public...OK\r\n", text, StringComparison.Ordinal);
        Assert.Contains("echo *** *** ***\r\n", text, StringComparison.Ordinal);
        Assert.Contains(" Update state (0x61) downloading, progress: 10.00 (10 / 100)\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Success! App '232330' fully installed.\r\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n\r\n", text, StringComparison.Ordinal);
        foreach (var hidden in (string[])["servers", "Servers", "1234567", "hunter2", "F7K2Q", "beta-secret"])
        {
            Assert.DoesNotContain(hidden, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ARetryIsNotedInTheServersConsole()
    {
        _processes.OnStarted = (process, _) =>
        {
            if (_processes.Started.Count == 1)
            {
                process.Print("ERROR! Failed to install app '232330' (Missing configuration)\r\n");
                process.Exit(8);
                return;
            }

            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();
        var console = new Servers.ServerConsole(new Servers.ConsoleBuffer(TimeProvider.System));

        await runner.RunAsync(Job(), Report, console, TestContext.Current.CancellationToken);

        var text = string.Concat(console.Buffer.Read(null, int.MaxValue).Select(e => e.Text));
        Assert.Contains("[Pulsar] SteamCMD downloads app 232330 anonymously", text, StringComparison.Ordinal);
        Assert.Contains("[Pulsar] ERROR! Failed to install app '232330' (Missing configuration) Trying again in 0 s (attempt 2 of 3)", text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheCommandLineSetsTheDirectoryBeforeLoggingIn()
    {
        var arguments = SteamCmdRunner.Arguments(Job() with { Beta = "public_beta", BetaPassword = "pw", Validate = true });

        Assert.Equal(
        [
            "+@ShutdownOnFailedCommand", "1", "+@NoPromptForPassword", "1", "+force_install_dir", Path.Combine(_root, "server"), "+login", "anonymous",
            "+app_update", "232330", "-beta", "public_beta", "-betapassword", "pw", "validate", "+quit",
        ], arguments);
        Assert.DoesNotContain("pw", Job().ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("x +quit")]
    [InlineData("+quit")]
    [InlineData("-beta")]
    [InlineData("a\"b")]
    [InlineData("tab\there")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    public async Task ABetaPasswordSteamCmdWouldNotReceiveWholeFailsTheInstall(string password)
    {
        // SteamCMD splits its command line on spaces and reads "+..." as one of its commands.
        _processes.OnStarted = (process, _) =>
        {
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        var failed = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { Beta = "public_beta", BetaPassword = password }, Report, TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.beta_password_invalid", failed.Code);
        Assert.DoesNotContain(password, failed.Message, StringComparison.Ordinal);
        Assert.Empty(_processes.Specs);
        Assert.Throws<GameProcessException>(() => SteamCmdRunner.Arguments(Job() with { Beta = "public_beta", BetaPassword = password }));
    }

    [Fact]
    public async Task ASelfUpdateRunsSteamCmdAgainWithoutCountingAsAFailure()
    {
        _processes.OnStarted = (process, _) =>
        {
            if (_processes.Started.Count == 1)
            {
                process.Print("[ 50%] Downloading update (1,000 of 2,000 KB)...\r\n");
                process.Exit(7);
                return;
            }

            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job(), Report, TestContext.Current.CancellationToken);

        Assert.Equal(2, _processes.Started.Count);
        Assert.Contains(("preparing", null), _progress);
    }

    [Fact]
    public async Task TransientFailuresAreRetried()
    {
        _processes.OnStarted = (process, _) =>
        {
            if (_processes.Started.Count == 1)
            {
                process.Print("ERROR! Failed to install app '232330' (Missing configuration)\r\n");
                process.Exit(8);
                return;
            }

            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job(), Report, TestContext.Current.CancellationToken);

        Assert.Equal(2, _processes.Started.Count);
        Assert.Contains(("retrying", null), _progress);
    }

    [Fact]
    public async Task AttemptsAreBounded()
    {
        _processes.OnStarted = (process, _) => process.Exit(8);
        using var runner = Runner();

        var error = await Assert.ThrowsAsync<GameProcessException>(() => runner.RunAsync(Job(), Report, TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.failed", error.Code);
        Assert.Equal(3, _processes.Started.Count);
        Assert.Contains("exited with code 8", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFullDiskIsNotRetried()
    {
        _processes.OnStarted = (process, _) =>
        {
            process.Print("Error! App '730' state is 0x202 after update job.\r\n");
            process.Exit(8);
        };
        using var runner = Runner();

        var error = await Assert.ThrowsAsync<GameProcessException>(() => runner.RunAsync(Job(), Report, TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.disk", error.Code);
        Assert.Single(_processes.Started);
    }

    [Fact]
    public async Task AnInstallStuckInState0x6IsResetAndValidated()
    {
        // SteamCMD cannot update files whose build it has no manifests for (copied from another install, or an
        // interrupted update): its app manifest goes, and a validating run checks every file instead.
        var manifest = Path.Combine(_root, "server", "steamapps", "appmanifest_232330.acf");
        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
        File.WriteAllText(manifest, "\"AppState\" { \"StateFlags\" \"6\" }");
        var manifestAtSecondRun = true;
        _processes.OnStarted = (process, _) =>
        {
            if (_processes.Started.Count == 1)
            {
                process.Print("Error! App '232330' state is 0x6 after update job.\r\n");
                process.Exit(8);
                return;
            }

            manifestAtSecondRun = File.Exists(manifest);
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job(), Report, TestContext.Current.CancellationToken);

        Assert.False(manifestAtSecondRun);
        Assert.DoesNotContain("validate", _processes.Specs[0].Arguments);
        Assert.Contains("validate", _processes.Specs[1].Arguments);
        Assert.Contains(("retrying", null), _progress);
    }

    [Fact]
    public async Task AWorkshopRunWithAnItemThatFailedFailsAtOnceThoughSteamCmdExitsWithZero()
    {
        // Seen with the real SteamCMD (2026-11-30): the first item downloaded, the second missing, exit code 0.
        _processes.OnStarted = (process, _) =>
        {
            process.Print("Success. Downloaded item 3720904511 to \"c:\\servers\\steamapps\\workshop\\content\\440900\\3720904511\" (2854371 bytes) Downloading item 1 ...\r\n");
            process.Print("ERROR! Download item 1 failed (File Not Found).Unloading Steam API...OK\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        var error = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { AppId = 440900, WorkshopItems = [3720904511, 1] }, Report, TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.workshop_item_unavailable", error.Code);
        Assert.Single(_processes.Started); // not tried again: the item stays missing
    }

    [Fact]
    public async Task AnInstallStillStuckAfterItsResetFails()
    {
        var manifest = Path.Combine(_root, "server", "steamapps", "appmanifest_232330.acf");
        _processes.OnStarted = (process, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            File.WriteAllText(manifest, "written again");
            process.Print("Error! App '232330' state is 0x6 after update job.\r\n");
            process.Exit(8);
        };
        using var runner = Runner();

        var error = await Assert.ThrowsAsync<GameProcessException>(() => runner.RunAsync(Job(), Report, TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.failed", error.Code);
        Assert.Equal(3, _processes.Started.Count);
        Assert.True(File.Exists(manifest)); // reset once, not at every attempt
        Assert.All(_processes.Specs.Skip(1), spec => Assert.Contains("validate", spec.Arguments));
    }

    [Fact]
    public async Task CancellingKillsSteamCmd()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _processes.OnStarted = (process, _) =>
        {
            process.Print(" Update state (0x61) downloading, progress: 1.00 (1 / 100)\r\n");
            cancel.CancelAfter(TimeSpan.FromMilliseconds(50));
        };
        using var runner = Runner();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Job(), Report, cancel.Token));

        Assert.Equal(1, Assert.Single(_processes.Started).TerminatedWith);
    }

    [Fact]
    public async Task AStuckRunIsKilledAndRetried()
    {
        var clock = new FakeTimeProvider();
        _processes.OnStarted = (process, _) =>
        {
            if (_processes.Started.Count == 2)
            {
                process.Print("Success! App '232330' fully installed.\r\n");
                process.Exit(0);
            }
        };
        using var runner = Runner(clock);

        var run = runner.RunAsync(Job(), Report, TestContext.Current.CancellationToken);
        while (_processes.Started.Count == 0)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        clock.Advance(TimeSpan.FromMinutes(11));
        while (_processes.Started.Count < 2)
        {
            clock.Advance(TimeSpan.FromSeconds(10)); // the retry delay
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        await run;
        Assert.Equal(1, _processes.Started[0].TerminatedWith);
    }

    [Fact]
    public async Task TheServersCopyIsKeptOnceItExists()
    {
        var copy = Path.Combine(_root, "server", ".pulsar", "steamcmd", "steamcmd.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.WriteAllText(copy, "updated by itself");
        _processes.OnStarted = (process, _) =>
        {
            process.Print("Success! App '232330' already up to date.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job(), Report, TestContext.Current.CancellationToken);

        Assert.Equal("updated by itself", File.ReadAllText(copy));
        Assert.Equal(0, _source.Calls);
    }

    [Fact]
    public async Task ARunWithAnAccountRebuildsTheServersCopyFromTheBootstrapper()
    {
        // The server's account controls its copy: a replaced steamcmd.exe or a DLL planted beside it would get the password.
        var folder = Path.Combine(_root, "server", ".pulsar", "steamcmd");
        Directory.CreateDirectory(Path.Combine(folder, "package"));
        File.WriteAllText(Path.Combine(folder, "steamcmd.exe"), "planted");
        File.WriteAllText(Path.Combine(folder, "version.dll"), "planted");
        File.WriteAllText(Path.Combine(folder, "package", "steam_cmd_win32.zip"), "planted");
        var seen = new List<string>();
        _processes.OnStarted = (process, _) =>
        {
            seen.Add(string.Join(",", Directory.EnumerateFileSystemEntries(folder).Select(e => Path.GetFileName(e)).Order(StringComparer.Ordinal)));
            seen.Add(File.ReadAllText(Path.Combine(folder, "steamcmd.exe")));
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job() with { Login = new SteamLogin(Guid.NewGuid(), "servers", "hunter2-password") }, Report,
            TestContext.Current.CancellationToken);

        Assert.Equal(["steamcmd.exe", "bootstrapper"], seen);
        Assert.Equal(1, _source.Calls);
    }

    [Fact]
    public void AnAccountSignsInWithItsPasswordOrItsCachedLogin()
    {
        var login = new SteamLogin(Guid.NewGuid(), "servers", "hunter2-password", "F7K2Q");

        var full = SteamCmdRunner.Arguments(Job() with { Login = login });
        var cached = SteamCmdRunner.Arguments(Job() with { Login = login with { GuardCode = null } }, cachedLogin: true);

        Assert.Equal(["+login", "servers", "hunter2-password", "F7K2Q", "+app_update"], full.SkipWhile(a => a != "+login").Take(5));
        Assert.Equal(["+login", "servers", "+app_update"], cached.SkipWhile(a => a != "+login").Take(3));
        Assert.DoesNotContain("hunter2", (Job() with { Login = login }).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCachedLoginIsKeptByTheAgentAndLentForEachRunOnly()
    {
        var account = Guid.NewGuid();
        var login = new SteamLogin(account, "servers", "hunter2-password");
        var seen = new List<string?>();
        _processes.OnStarted = (process, spec) =>
        {
            // What SteamCMD finds when it starts, and the login it caches when it is done.
            seen.Add(File.Exists(CachedLogin) ? File.ReadAllText(CachedLogin) : null);
            Directory.CreateDirectory(Path.GetDirectoryName(CachedLogin)!);
            File.WriteAllText(CachedLogin, $"token-{_processes.Started.Count}");
            process.Print("Logging in user 'servers' to Steam Public...OK\r\nSuccess! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job() with { Login = login }, Report, TestContext.Current.CancellationToken);
        Assert.False(File.Exists(CachedLogin)); // never left in the server's folder
        Assert.Equal("token-1", Cached(account));

        await runner.RunAsync(Job() with { Login = login }, Report, TestContext.Current.CancellationToken);

        Assert.Equal([null, "token-1"], seen);
        Assert.Contains("hunter2-password", _processes.Specs[0].Arguments);
        Assert.DoesNotContain("hunter2-password", _processes.Specs[1].Arguments); // the cached login spares the password
        Assert.Equal("token-2", Cached(account));
        Assert.False(File.Exists(CachedLogin));
    }

    [Fact]
    public async Task ACachedLoginSteamRefusesIsForgottenAndThePasswordUsed()
    {
        var account = Guid.NewGuid();
        _logins.Save(new SteamLogin(account, "servers", "hunter2-password"), "expired"u8.ToArray());
        _processes.OnStarted = (process, spec) =>
        {
            if (!spec.Arguments.Contains("hunter2-password"))
            {
                process.Print("Logging in user 'servers' to Steam Public...FAILED (Invalid Password)\r\n");
                process.Exit(5);
                return;
            }

            File.WriteAllText(CachedLogin, "fresh");
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job() with { Login = new SteamLogin(account, "servers", "hunter2-password") }, Report, TestContext.Current.CancellationToken);

        Assert.Equal(2, _processes.Started.Count);
        Assert.Equal("fresh", Cached(account));
    }

    [Fact]
    public async Task ACachedLoginThatFailsBeforeTheAppIsDroppedAndThePasswordUsedOnce()
    {
        // An expired cache does not always say so: anything but an error about the app drops it, once.
        var account = Guid.NewGuid();
        var login = new SteamLogin(account, "servers", "hunter2-password");
        using (var runner = Runner())
        {
            _processes.OnStarted = (process, _) =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachedLogin)!);
                File.WriteAllText(CachedLogin, "first");
                process.Print("Success! App '232330' fully installed.\r\n");
                process.Exit(0);
            };
            await runner.RunAsync(Job() with { Login = login }, Report, TestContext.Current.CancellationToken);

            _processes.OnStarted = (process, spec) =>
            {
                if (!spec.Arguments.Contains("hunter2-password"))
                {
                    process.Exit(8);
                    return;
                }

                File.WriteAllText(CachedLogin, "fresh");
                process.Print("Success! App '232330' fully installed.\r\n");
                process.Exit(0);
            };
            await runner.RunAsync(Job() with { Login = login }, Report, TestContext.Current.CancellationToken);
        }

        Assert.Equal(3, _processes.Started.Count);
        Assert.Contains("hunter2-password", _processes.Specs[2].Arguments);
        Assert.Equal("fresh", Cached(account));
    }

    [Fact]
    public async Task AnErrorAboutTheAppKeepsTheCachedLogin()
    {
        var account = Guid.NewGuid();
        var login = new SteamLogin(account, "servers", "hunter2-password");
        _processes.OnStarted = (process, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachedLogin)!);
            File.WriteAllText(CachedLogin, "token");
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();
        await runner.RunAsync(Job() with { Login = login }, Report, TestContext.Current.CancellationToken);
        _processes.OnStarted = (process, _) =>
        {
            if (_processes.Started.Count == 2)
            {
                process.Print("ERROR! Failed to install app '232330' (Missing configuration)\r\n");
                process.Exit(8);
                return;
            }

            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };

        await runner.RunAsync(Job() with { Login = login }, Report, TestContext.Current.CancellationToken);

        Assert.Equal(3, _processes.Started.Count);
        Assert.All(_processes.Specs.Skip(1), spec => Assert.DoesNotContain("hunter2-password", spec.Arguments));
    }

    [Fact]
    public async Task ACachedLoginIsNotUsedOnceTheAccountsPasswordChanged()
    {
        var account = Guid.NewGuid();
        var seen = new List<string?>();
        _processes.OnStarted = (process, _) =>
        {
            seen.Add(File.Exists(CachedLogin) ? File.ReadAllText(CachedLogin) : null);
            Directory.CreateDirectory(Path.GetDirectoryName(CachedLogin)!);
            File.WriteAllText(CachedLogin, $"token-{_processes.Started.Count}");
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job() with { Login = new SteamLogin(account, "servers", "hunter2-password") }, Report, TestContext.Current.CancellationToken);
        await runner.RunAsync(Job() with { Login = new SteamLogin(account, "servers", "new-password") }, Report, TestContext.Current.CancellationToken);
        await runner.RunAsync(Job() with { Login = new SteamLogin(account, "renamed", "new-password") }, Report, TestContext.Current.CancellationToken);

        Assert.Equal([null, null, null], seen);
        Assert.Contains("new-password", _processes.Specs[1].Arguments);
        Assert.Contains("new-password", _processes.Specs[2].Arguments);
    }

    [Fact]
    public async Task ARetryAfterSigningInWithACodeUsesTheLoginItCached()
    {
        // The code is spent: the retry signs in with what the first run cached.
        var account = Guid.NewGuid();
        var seen = new List<string?>();
        _processes.OnStarted = (process, _) =>
        {
            seen.Add(File.Exists(CachedLogin) ? File.ReadAllText(CachedLogin) : null);
            Directory.CreateDirectory(Path.GetDirectoryName(CachedLogin)!);
            File.WriteAllText(CachedLogin, $"token-{_processes.Started.Count}");
            if (_processes.Started.Count == 1)
            {
                process.Print("ERROR! Failed to install app '232330' (Missing configuration)\r\n");
                process.Exit(8);
                return;
            }

            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job() with { Login = new SteamLogin(account, "servers", "hunter2-password", "F7K2Q") }, Report,
            TestContext.Current.CancellationToken);

        Assert.Equal([null, "token-1"], seen);
        Assert.Equal(["+login", "servers", "+app_update"], _processes.Specs[1].Arguments.SkipWhile(a => a != "+login").Take(3));
        Assert.Equal("token-2", Cached(account));
    }

    [Fact]
    public async Task OutputIsReadBeforeTheSecretsAreBlankedOut()
    {
        // A one-letter password and a five-digit code also appear in what SteamCMD prints for other reasons.
        _processes.OnStarted = (process, _) =>
        {
            process.Print(" Update state (0x61) downloading, progress: 10.00 (10000 / 100000)\r\nSuccess! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job() with { Login = new SteamLogin(Guid.NewGuid(), "servers", "e", "10000") }, Report, TestContext.Current.CancellationToken);

        Assert.Single(_processes.Started);
        Assert.Contains(("downloading", 10), _progress);
    }

    [Fact]
    public async Task AStopAtASteamGuardPromptAsksForTheCode()
    {
        var account = Guid.NewGuid();
        _processes.OnStarted = (process, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachedLogin)!);
            File.WriteAllText(CachedLogin, "half a login");
            // The prompt has no line end, and SteamCMD would wait for it forever.
            process.Print("This computer has not been authenticated for your account using Steam Guard.\r\nSteam Guard code:");
        };
        using var runner = Runner();

        var error = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { Login = new SteamLogin(account, "servers", "hunter2-password") }, Report, TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.guard_required", error.Code);
        Assert.Equal(1, Assert.Single(_processes.Started).TerminatedWith);
        Assert.Null(Cached(account));
        Assert.False(File.Exists(CachedLogin));
    }

    [Fact]
    public async Task ThePasswordNeverReachesTheErrorOrTheLog()
    {
        _processes.OnStarted = (process, _) =>
        {
            process.Print("login servers hunter2-password\r\nLogin Failure: Invalid Password\r\n");
            process.Exit(5);
        };
        using var runner = Runner();

        var error = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { Login = new SteamLogin(Guid.NewGuid(), "servers", "hunter2-password") }, Report, TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.login_failed", error.Code);
        Assert.Single(_processes.Started); // a refused password is not tried again
        Assert.DoesNotContain("hunter2", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AccountIdentityIsRemovedFromOperationErrors()
    {
        _processes.OnStarted = (process, _) =>
        {
            process.Print("Logging in user 'SERVERS' [U:1:1234] to Steam Public...FAILED (Invalid Password)\r\n");
            process.Exit(5);
        };
        using var runner = Runner();

        var error = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { Login = new SteamLogin(Guid.NewGuid(), "servers", "hunter2-password") }, Report,
                TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.login_failed", error.Code);
        Assert.DoesNotContain("servers", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[U:1:1234]", error.Message, StringComparison.Ordinal);
        Assert.Single(_processes.Started);
    }

    [Fact]
    public async Task RunsOfOneAccountWaitForEachOther()
    {
        var gate = new TaskCompletionSource();
        var login = new SteamLogin(Guid.NewGuid(), "servers", "hunter2-password");
        _processes.OnStarted = async (process, _) =>
        {
            if (_processes.Started.Count == 1)
            {
                await gate.Task;
            }

            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        var first = runner.RunAsync(Job() with { Login = login }, Report, TestContext.Current.CancellationToken);
        var second = runner.RunAsync(Job() with { ServerRoot = Path.Combine(_root, "other"), Login = login }, Report, TestContext.Current.CancellationToken);
        var anonymous = runner.RunAsync(Job() with { ServerRoot = Path.Combine(_root, "third") }, Report, TestContext.Current.CancellationToken);
        await anonymous; // another account (or none) is not held up

        Assert.Equal(2, _processes.Started.Count);
        gate.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(3, _processes.Started.Count);
    }

    [Fact]
    public async Task ALoginTheServersOwnProcessMayHavePlantedIsNotKept()
    {
        // A process of the server's account that outlived the sweep before the install could write config.vdf itself.
        var account = Guid.NewGuid();
        _processes.StraysKilled = 1;
        _processes.OnStarted = (process, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachedLogin)!);
            File.WriteAllText(CachedLogin, "planted");
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job() with { Login = new SteamLogin(account, "servers", "hunter2-password") }, Report, TestContext.Current.CancellationToken);

        Assert.Equal(1, _processes.StraySweeps);
        Assert.Null(Cached(account));
        Assert.False(File.Exists(CachedLogin));
    }

    [Fact]
    public async Task ALentLoginLeavesTheServerFolderEvenWhenTheSweepFails()
    {
        // The sweep could not tell whether anything of the account ran outside the Job: the login is neither left for the
        // server to read nor kept.
        var account = Guid.NewGuid();
        _processes.SweepFails = new GameProcessException("server.stray_processes", "The account's processes could not be listed.");
        _processes.OnStarted = (process, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachedLogin)!);
            File.WriteAllText(CachedLogin, "token");
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { Login = new SteamLogin(account, "servers", "hunter2-password") }, Report, TestContext.Current.CancellationToken));

        Assert.False(File.Exists(CachedLogin));
        Assert.Null(Cached(account));
    }

    [Fact]
    public async Task ALoginIsKeptWhenNothingOutsideTheJobWasRunning()
    {
        var account = Guid.NewGuid();
        _processes.OnStarted = (process, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachedLogin)!);
            File.WriteAllText(CachedLogin, "token");
            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job() with { Login = new SteamLogin(account, "servers", "hunter2-password") }, Report, TestContext.Current.CancellationToken);

        Assert.Equal(1, _processes.StraySweeps);
        Assert.Equal("token", Cached(account));
    }

    [Theory]
    [InlineData("Steam Gu", "ard code:")] // split across reads
    [InlineData("Steam \u001b[0mGuard code", ":")] // a VT sequence inside
    [InlineData("\u001b[1mSteam Guar", "d code:")]
    public async Task ASteamGuardPromptSplitAcrossReadsIsStillSeen(string first, string second)
    {
        _processes.OnStarted = async (process, _) =>
        {
            process.Print(first);
            await Task.Delay(50);
            process.Print(second);
        };
        using var runner = new SteamCmdRunner(_processes, _source, new DirectServerFiles(), new DirectServerFileManager(), _logins,
            new SteamCmdOptions { RetryDelays = [TimeSpan.Zero], StallTimeout = TimeSpan.FromSeconds(3) }, TimeProvider.System, NullLogger<SteamCmdRunner>.Instance);

        var error = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { Login = new SteamLogin(Guid.NewGuid(), "servers", "hunter2-password") }, Report, TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.guard_required", error.Code);
        Assert.Equal(1, Assert.Single(_processes.Started).TerminatedWith);
    }

    [Fact]
    public async Task AGuardLineWhoseEndArrivesInALaterReadStopsSteamCmdToo()
    {
        // The line completes in the read after the one that began it: no read holds the phrase whole, and nothing follows it.
        _processes.OnStarted = async (process, _) =>
        {
            process.Print("This computer has not been authenticated for your account using Steam ");
            await Task.Delay(50);
            process.Print("Guard.\r\n");
        };
        using var runner = new SteamCmdRunner(_processes, _source, new DirectServerFiles(), new DirectServerFileManager(), _logins,
            new SteamCmdOptions { RetryDelays = [TimeSpan.Zero], StallTimeout = TimeSpan.FromMinutes(5) }, TimeProvider.System,
            NullLogger<SteamCmdRunner>.Instance);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { Login = new SteamLogin(Guid.NewGuid(), "servers", "hunter2-password") }, Report, limit.Token));

        Assert.Equal("steamcmd.guard_required", error.Code);
    }

    /// <summary>
    /// A server's own copy of an anonymous SteamCMD is its game's to change: one that prints now and then and never ends
    /// does not hold one of the node's install slots for good (audit of 1.1.4).
    /// </summary>
    [Fact]
    public async Task ARunThatKeepsPrintingButNeverEndsIsStoppedAtItsTimeLimit()
    {
        using var printing = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _processes.OnStarted = async (process, _) =>
        {
            try
            {
                while (true)
                {
                    process.Print(".");
                    await Task.Delay(100, printing.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // The test is over.
            }
        };
        using var runner = new SteamCmdRunner(_processes, _source, new DirectServerFiles(), new DirectServerFileManager(), _logins,
            new SteamCmdOptions { RetryDelays = [TimeSpan.Zero], MaxAttempts = 1, StallTimeout = TimeSpan.FromMinutes(5), MaxRunTime = TimeSpan.FromSeconds(1) },
            TimeProvider.System, NullLogger<SteamCmdRunner>.Instance);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));

        var error = await Assert.ThrowsAsync<GameProcessException>(() => runner.RunAsync(Job(), Report, limit.Token));
        await printing.CancelAsync();

        Assert.Contains("ran for more than", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(_processes.Started).TerminatedWith);
    }

    [Fact]
    public void AProgressLineWithNumbersNoDownloadHasIsNotProgressAndNotAnError() =>
        Assert.IsNotType<SteamCmdLine.Progress>(SteamCmdOutput.Parse(
            "Update state (0x61) downloading, progress: 9.44 (99999999999999999999999999 / 99999999999999999999999999999)"));

    [Fact]
    public async Task TheBetaPasswordIsBlankedOutOfWhatIsReported()
    {
        _processes.OnStarted = (process, _) =>
        {
            process.Print("ERROR! Failed to install app '232330' (Invalid Password: s3cretbeta)\r\n");
            process.Exit(8);
        };
        using var runner = Runner();

        var error = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { Beta = "public_beta", BetaPassword = "s3cretbeta" }, Report, TestContext.Current.CancellationToken));

        Assert.DoesNotContain("s3cretbeta", error.Message, StringComparison.Ordinal);
        Assert.Contains("***", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("x +quit")]
    [InlineData("+quit")]
    [InlineData("-x")]
    [InlineData("a\"b")]
    [InlineData("tab\there")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    public async Task AnAccountPasswordSteamCmdWouldNotReceiveWholeFailsBeforeItStarts(string password)
    {
        _processes.OnStarted = (process, _) => process.Exit(8);
        using var runner = Runner();

        var failed = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { Login = new SteamLogin(Guid.NewGuid(), "servers", password) }, Report, TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.login_failed", failed.Code);
        Assert.DoesNotContain(password, failed.Message, StringComparison.Ordinal);
        Assert.Empty(_processes.Specs);
        Assert.Throws<GameProcessException>(() => SteamCmdRunner.Arguments(Job() with { Login = new SteamLogin(Guid.NewGuid(), "servers", password) }));
    }

    [Theory]
    [InlineData("ab c1")]
    [InlineData("+quit")]
    [InlineData("12")]
    [InlineData("1234567")]
    [InlineData("ab\"12")]
    public async Task AGuardCodeThatIsNotFiveLettersOrDigitsFailsBeforeSteamCmdStarts(string code)
    {
        _processes.OnStarted = (process, _) => process.Exit(8);
        using var runner = Runner();

        var failed = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.RunAsync(Job() with { Login = new SteamLogin(Guid.NewGuid(), "servers", "hunter2-password", code) }, Report,
                TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.guard_required", failed.Code);
        Assert.DoesNotContain(code, failed.Message, StringComparison.Ordinal);
        Assert.Empty(_processes.Specs);
    }

    [Fact]
    public void ALaunchSpecPrintsNeitherItsArgumentsNorItsEnvironment()
    {
        var spec = new ProcessLaunchSpec(Guid.NewGuid(), _root, SteamCmdRunner.Executable, ["+login", "servers", "hunter2-password"], ".",
            new Dictionary<string, string> { ["TOKEN"] = "env-secret" }, ConsoleMode.Pty, ConsoleEncoding.Utf8, ProcessIdentity.CurrentUser);

        var text = spec.ToString();

        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("env-secret", text, StringComparison.Ordinal);
        Assert.Contains(SteamCmdRunner.Executable, text, StringComparison.Ordinal);
        Assert.Contains("3", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLatestBuildIsAskedAnonymouslyAndKeptOutOfTheConsole()
    {
        var cache = Path.Combine(_root, "server", ".pulsar", "steamcmd", "appcache", "appinfo.vdf");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, "stale");
        _processes.OnStarted = (process, _) =>
        {
            Assert.False(File.Exists(cache)); // SteamCMD asks Steam again instead of printing what it cached
            process.Print(SteamBuildsTests.AppInfo.ReplaceLineEndings("\r\n") + "\r\n");
            process.Exit(0);
        };
        using var runner = Runner();

        var build = await runner.LatestBuildAsync(Query(), TestContext.Current.CancellationToken);

        Assert.Equal("20476133", build);
        var spec = Assert.Single(_processes.Specs);
        Assert.Equal(["+@ShutdownOnFailedCommand", "1", "+@NoPromptForPassword", "1", "+login", "anonymous", "+app_info_update", "1",
            "+app_info_print", "896660", "+quit"], spec.Arguments);
        Assert.Equal(ProcessIdentity.Account("pulsar_abcd2345"), spec.Identity);
        Assert.Equal("bootstrapper", File.ReadAllText(Path.Combine(_root, "server", ".pulsar", "steamcmd", "steamcmd.exe")));
    }

    [Fact]
    public async Task ABranchIsAskedByName()
    {
        _processes.OnStarted = (process, _) =>
        {
            process.Print(SteamBuildsTests.AppInfo.ReplaceLineEndings("\r\n"));
            process.Exit(0);
        };
        using var runner = Runner();

        Assert.Equal("20500001", await runner.LatestBuildAsync(Query() with { Branch = "public-test" }, TestContext.Current.CancellationToken));
        var missing = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.LatestBuildAsync(Query() with { Branch = "experimental" }, TestContext.Current.CancellationToken));
        Assert.Equal("steamcmd.no_build", missing.Code);
        Assert.Contains("'experimental'", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACopyThatUpdatedItselfIsRunAgain()
    {
        _processes.OnStarted = (process, _) =>
        {
            if (_processes.Specs.Count == 1)
            {
                process.Print("[  0%] Checking for available updates...\r\n[----] Verifying installation...\r\n");
                process.Exit(7);
                return;
            }

            process.Print(SteamBuildsTests.AppInfo.ReplaceLineEndings("\r\n"));
            process.Exit(0);
        };
        using var runner = Runner();

        Assert.Equal("20476133", await runner.LatestBuildAsync(Query(), TestContext.Current.CancellationToken));
        Assert.Equal(2, _processes.Specs.Count);
    }

    [Fact]
    public async Task ACheckThatSteamCmdLeavesWithoutTheInfoIsAskedAgain()
    {
        // As a node saw on 2026-10-30: exit code 1 and no info, then the same command answered at once.
        _processes.OnStarted = (process, _) =>
        {
            if (_processes.Specs.Count == 1)
            {
                process.Print("Connecting anonymously to Steam Public...OK\r\nWaiting for client config...OK\r\n");
                process.Exit(1);
                return;
            }

            process.Print(SteamBuildsTests.AppInfo.ReplaceLineEndings("\r\n"));
            process.Exit(0);
        };
        using var runner = Runner();

        Assert.Equal("20476133", await runner.LatestBuildAsync(Query(), TestContext.Current.CancellationToken));
        Assert.Equal(2, _processes.Specs.Count);
    }

    [Fact]
    public async Task ACheckThatKeepsFailingSaysSoAfterItsRetries()
    {
        _processes.OnStarted = (process, _) => process.Exit(1);
        using var runner = Runner();

        var failed = await Assert.ThrowsAsync<GameProcessException>(() => runner.LatestBuildAsync(Query(), TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.no_build", failed.Code);
        Assert.Equal(2, _processes.Specs.Count); // once, and once more per retry delay
    }

    [Fact]
    public async Task AFailedSignInIsTheChecksFailure()
    {
        _processes.OnStarted = (process, _) =>
        {
            process.Print("Connecting anonymously to Steam Public...FAILED (Rate Limit Exceeded)\r\n");
            process.Exit(5);
        };
        using var runner = Runner();

        var failed = await Assert.ThrowsAsync<GameProcessException>(() => runner.LatestBuildAsync(Query(), TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.rate_limited", failed.Code);
    }

    [Fact]
    public async Task NoCheckWhileTheServersSteamCmdInstalls()
    {
        var installing = new TaskCompletionSource();
        _processes.OnStarted = (process, spec) =>
        {
            if (spec.Arguments.Contains("+app_update"))
            {
                installing.TrySetResult();
                return; // still installing
            }

            process.Print(SteamBuildsTests.AppInfo.ReplaceLineEndings("\r\n"));
            process.Exit(0);
        };
        using var runner = Runner();
        var job = Job();
        var install = runner.RunAsync(job, Report, TestContext.Current.CancellationToken);
        await installing.Task.WaitAsync(TestContext.Current.CancellationToken);

        var busy = await Assert.ThrowsAsync<GameProcessException>(() =>
            runner.LatestBuildAsync(Query() with { ServerId = job.ServerId }, TestContext.Current.CancellationToken));
        Assert.Equal("steamcmd.busy", busy.Code);
        // Another server's check runs meanwhile.
        Assert.Equal("20476133", await runner.LatestBuildAsync(Query(), TestContext.Current.CancellationToken));

        _processes.Started[0].Print("Success! App '232330' fully installed.\r\n");
        _processes.Started[0].Exit(0);
        await install;
    }

    [Fact]
    public async Task AnInstallWaitsForACheckOfTheSameServer()
    {
        var checking = new TaskCompletionSource();
        _processes.OnStarted = (process, spec) =>
        {
            if (spec.Arguments.Contains("+app_info_print"))
            {
                checking.TrySetResult();
                return; // the check is still running
            }

            process.Print("Success! App '232330' fully installed.\r\n");
            process.Exit(0);
        };
        using var runner = Runner();
        var job = Job();
        var check = runner.LatestBuildAsync(Query() with { ServerId = job.ServerId }, TestContext.Current.CancellationToken);
        await checking.Task.WaitAsync(TestContext.Current.CancellationToken);

        var install = runner.RunAsync(job, Report, TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Single(_processes.Specs);
        Assert.False(install.IsCompleted);

        _processes.Started[0].Print(SteamBuildsTests.AppInfo.ReplaceLineEndings("\r\n"));
        _processes.Started[0].Exit(0);
        Assert.Equal("20476133", await check);
        await install;
        Assert.Equal(2, _processes.Specs.Count);
    }

    [Fact]
    public async Task ACheckThatTakesTooLongIsAbandoned()
    {
        _processes.OnStarted = (_, _) => { }; // never exits
        using var runner = new SteamCmdRunner(_processes, _source, new DirectServerFiles(), new DirectServerFileManager(), _logins,
            new SteamCmdOptions { CheckTimeout = TimeSpan.FromMilliseconds(200) }, TimeProvider.System, NullLogger<SteamCmdRunner>.Instance);

        var failed = await Assert.ThrowsAsync<GameProcessException>(() => runner.LatestBuildAsync(Query(), TestContext.Current.CancellationToken));

        Assert.Equal("steamcmd.timed_out", failed.Code);
        Assert.Equal(1, _processes.Last.TerminatedWith);
    }

    private string CachedLogin => Path.Combine(_root, "server", ".pulsar", "steamcmd", "config", "config.vdf");

    /// <summary>The login the agent keeps for the account, while its password is still hunter2-password.</summary>
    private string? Cached(Guid account) =>
        _logins.Load(new SteamLogin(account, "servers", "hunter2-password")) is { } login ? System.Text.Encoding.UTF8.GetString(login) : null;

    private SteamCmdRunner Runner(TimeProvider? clock = null) => new(_processes, _source, new DirectServerFiles(), new DirectServerFileManager(), _logins,
        new SteamCmdOptions { RetryDelays = clock is null ? [TimeSpan.Zero] : [TimeSpan.FromSeconds(10)] }, clock ?? TimeProvider.System,
        NullLogger<SteamCmdRunner>.Instance);

    private SteamCmdJob Job() => new(Guid.NewGuid(), Path.Combine(_root, "server"), ProcessIdentity.Account("pulsar_abcd2345"), 232330, null, null, false);

    private SteamBuildQuery Query() => new(Guid.NewGuid(), Path.Combine(_root, "server"), ProcessIdentity.Account("pulsar_abcd2345"), 896660,
        SteamBuilds.PublicBranch);

    private Task Report(string stage, double? percent)
    {
        lock (_progress)
        {
            _progress.Add((stage, percent));
        }

        return Task.CompletedTask;
    }

    private sealed class FakeSource(string path) : ISteamCmdSource
    {
        public int Calls { get; private set; }

        public Task<string> GetAsync(CancellationToken cancellationToken)
        {
            Calls++;
            File.WriteAllText(path, "bootstrapper");
            return Task.FromResult(path);
        }
    }
}

/// <summary>A Linux node's SteamCMD (<see cref="SteamCmdLayout.Linux"/>): Valve's 32-bit program run straight, its data in a home of its own.</summary>
public sealed class LinuxSteamCmdRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pulsar-steamcmd-linux", Guid.NewGuid().ToString("N"));
    private readonly FakeProcessManager _processes = new();
    private readonly LinuxSource _source;
    private readonly SteamLoginStore _logins;

    public LinuxSteamCmdRunnerTests()
    {
        Directory.CreateDirectory(_root);
        _source = new LinuxSource(Path.Combine(_root, "bootstrapper"));
        _logins = new SteamLoginStore(new AgentPaths(Path.Combine(_root, "agent")), new PlainStateProtector());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder => Path.Combine(_root, "server", ".pulsar", "steamcmd");

    private string CachedLogin => Path.Combine(Folder, "home", "Steam", "config", "config.vdf");

    [Fact]
    public async Task TheCopyIsValvesFilesAndRunsWithPipesAndAHomeOfItsOwn()
    {
        _processes.OnStarted = (process, _) =>
        {
            process.Print("Success! App '232330' fully installed.\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        var spec = Assert.Single(_processes.Specs);
        Assert.Equal(".pulsar/steamcmd/linux32/steamcmd", spec.Executable);
        Assert.Equal(".pulsar/steamcmd", spec.WorkingDirectory);
        Assert.Equal(ConsoleMode.Pipes, spec.ConsoleMode);
        Assert.Equal(".pulsar/steamcmd/home", spec.UserProfile);
        Assert.Equal("program", File.ReadAllText(Path.Combine(Folder, "linux32", "steamcmd")));
        Assert.Equal("library", File.ReadAllText(Path.Combine(Folder, "linux32", "libstdc++.so.6")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(Path.Combine(Folder, "linux32", "steamcmd")).HasFlag(UnixFileMode.UserExecute));
            Assert.False(File.GetUnixFileMode(Path.Combine(Folder, "linux32", "libstdc++.so.6")).HasFlag(UnixFileMode.UserExecute));
        }
    }

    [Fact]
    public async Task ExitCode42IsASelfUpdateAndExitCode7IsNot()
    {
        _processes.OnStarted = (process, _) =>
        {
            if (_processes.Started.Count <= 2)
            {
                process.Print("[----] Update complete, launching...\n");
                process.Exit(42);
                return;
            }

            process.Print("Success! App '232330' fully installed.\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.Equal(3, _processes.Started.Count);
    }

    [Fact]
    public async Task TheLoginIsLentInItsHomeAndTakenBack()
    {
        var account = Guid.NewGuid();
        var login = new SteamLogin(account, "servers", "hunter2-password");
        _processes.OnStarted = (process, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachedLogin)!);
            File.WriteAllText(CachedLogin, "token");
            process.Print("Logging in user 'servers' to Steam Public...OK\nSuccess! App '232330' fully installed.\n");
            process.Exit(0);
        };
        using var runner = Runner();

        await runner.RunAsync(Job() with { Login = login }, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.False(File.Exists(CachedLogin));
        Assert.Equal("token", _logins.Load(login) is { } kept ? System.Text.Encoding.UTF8.GetString(kept) : null);
    }

    [Fact]
    public void AForcedPlatformComesBeforeTheInstallFolderAndOnlyWindowsOrLinux()
    {
        var arguments = SteamCmdRunner.Arguments(Job() with { ForcePlatform = "windows" });

        Assert.Equal(["+@sSteamCmdForcePlatformType", "windows", "+force_install_dir"], arguments.SkipWhile(a => a != "+@sSteamCmdForcePlatformType").Take(3));
        Assert.DoesNotContain("+@sSteamCmdForcePlatformType", SteamCmdRunner.Arguments(Job()));
        Assert.Throws<GameProcessException>(() => SteamCmdRunner.Arguments(Job() with { ForcePlatform = "windows +quit" }));
    }

    [Theory]
    [InlineData(".pulsar/steamcmd/home")]
    [InlineData(".pulsar/steamcmd/home/Steam/config/config.vdf")]
    [InlineData(".PULSAR/SteamCMD/Home/Steam/userdata")]
    public void ItsHomeIsKeptFromTheFileManager(string path)
    {
        Assert.True(FileCommands.IsSteamLogin(path));
    }

    private SteamCmdRunner Runner() => new(_processes, _source, new DirectServerFiles(), new DirectServerFileManager(), _logins,
        new SteamCmdOptions { RetryDelays = [TimeSpan.Zero] }, TimeProvider.System, NullLogger<SteamCmdRunner>.Instance);

    private SteamCmdJob Job() => new(Guid.NewGuid(), Path.Combine(_root, "server"), ProcessIdentity.Account("pulsar_abcd2345"), 232330, null, null, false);

    private sealed class LinuxSource(string folder) : ISteamCmdSource
    {
        public SteamCmdLayout Layout => SteamCmdLayout.Linux;

        public Task<string> GetAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<SteamCmdFile>> GetFilesAsync(CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "steamcmd"), "program");
            File.WriteAllText(Path.Combine(folder, "libstdc"), "library");
            return Task.FromResult<IReadOnlyList<SteamCmdFile>>(
            [
                new SteamCmdFile("linux32/steamcmd", Path.Combine(folder, "steamcmd"), Executable: true),
                new SteamCmdFile("linux32/libstdc++.so.6", Path.Combine(folder, "libstdc"), Executable: false),
            ]);
        }
    }
}
