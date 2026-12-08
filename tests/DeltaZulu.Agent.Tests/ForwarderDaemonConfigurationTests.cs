using DeltaZulu.Agent.Daemon;
using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class ForwarderDaemonConfigurationTests
{
    [TestMethod]
    public void DefaultConfiguration_UsesWindowsFriendlyLocalForwarderPort()
    {
        var configuration = new ForwarderDaemonConfiguration();

        Assert.AreEqual(2514, configuration.InputConf.Port);
        Assert.AreEqual(2514, configuration.Transport.Endpoints[0].Port);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(101)]
    public void Validate_RejectsResourceQuotaCpuPercentOutsideSupportedRange(int cpuPercent)
    {
        var configuration = new ForwarderDaemonConfiguration {
            ResourceQuotas = new ForwarderDaemonResourceQuotaConfiguration {
                CpuPercent = cpuPercent
            }
        };

        var exception = Assert.ThrowsExactly<InvalidDataException>(() =>
            YamlForwarderDaemonConfigurationLoader.Validate(configuration, "dzagent.yaml"));
        Assert.Contains("resourceQuotas.cpuPercent must be between 1 and 100", exception.Message);
    }

    [TestMethod]
    public void YamlForwarderDaemonConfigurationLoader_LoadFile_LoadsResourceQuotaCpuPercent()
    {
        using var directory = new TemporaryDirectory();
        var configPath = Path.Combine(directory.Path, "dzagent.yaml");
        File.WriteAllText(configPath, """
            id: test-agent
            profilesPath: profiles
            pipeline:
              input:
                mode: profiles
              filter:
                mode: profiles
              output:
                mode: console
            buffer:
              path: ./buffer
            forwarder:
              endpoints:
                - host: 127.0.0.1
                  port: 6514
            resourceQuotas:
              cpuPercent: 20
            """);

        var configuration = new YamlForwarderDaemonConfigurationLoader().LoadFile(configPath);

        Assert.AreEqual(20, configuration.ResourceQuotas.CpuPercent);
    }


    [TestMethod]
    public void YamlForwarderDaemonConfigurationLoader_LoadFile_LoadsDiagnosticsSqliteSettings()
    {
        using var directory = new TemporaryDirectory();
        var configPath = Path.Combine(directory.Path, "dzagent.yaml");
        File.WriteAllText(configPath, """
            id: test-agent
            profilesPath: profiles
            pipeline:
              input:
                mode: profiles
              filter:
                mode: profiles
              output:
                mode: console
            buffer:
              path: ./buffer
            forwarder:
              endpoints:
                - host: 127.0.0.1
                  port: 6514
            diagnostics:
              sqliteFile: ./state/dzagent-metrics.sqlite
              sqliteIntervalSeconds: 3
            """);

        var configuration = new YamlForwarderDaemonConfigurationLoader().LoadFile(configPath);

        Assert.AreEqual("./state/dzagent-metrics.sqlite", configuration.Diagnostics.SqliteFile);
        Assert.AreEqual(3d, configuration.Diagnostics.SqliteIntervalSeconds);
    }

    [TestMethod]
    public void Validate_RejectsDiagnosticsSqliteIntervalOutsideSupportedRange()
    {
        var configuration = new ForwarderDaemonConfiguration {
            Diagnostics = new ForwarderDaemonDiagnosticsConfiguration {
                SqliteIntervalSeconds = 0
            }
        };

        var exception = Assert.ThrowsExactly<InvalidDataException>(() =>
            YamlForwarderDaemonConfigurationLoader.Validate(configuration, "dzagent.yaml"));
        Assert.Contains("diagnostics.sqliteIntervalSeconds must be greater than 0", exception.Message);
    }

    [TestMethod]
    public void Validate_AllowsForwarderCollectorInputWithConsoleOutput()
    {
        var configuration = new ForwarderDaemonConfiguration {
            Pipeline = new ForwarderDaemonPipelineConfiguration {
                Input = new ForwarderDaemonPipelineInputConfiguration { Mode = "forwarder" },
                Filter = new ForwarderDaemonPipelineFilterConfiguration { Mode = "passthrough" },
                Output = new ForwarderDaemonPipelineOutputConfiguration {
                    Mode = "console",
                    Encoding = "ndjson",
                    Transport = "console",
                    PrettyPrint = true
                }
            },
            InputConf = new ForwarderDaemonInputConfiguration {
                Address = "127.0.0.1",
                Port = 6514
            }
        };

        YamlForwarderDaemonConfigurationLoader.Validate(configuration, "dzcollector.yaml");
    }

    [TestMethod]
    public void Validate_RejectsForwardOutputForForwarderCollectorInput()
    {
        var configuration = new ForwarderDaemonConfiguration {
            Pipeline = new ForwarderDaemonPipelineConfiguration {
                Input = new ForwarderDaemonPipelineInputConfiguration { Mode = "forwarder" },
                Filter = new ForwarderDaemonPipelineFilterConfiguration { Mode = "passthrough" },
                Output = new ForwarderDaemonPipelineOutputConfiguration { Mode = "forward" }
            }
        };

        var exception = Assert.ThrowsExactly<InvalidDataException>(() =>
            YamlForwarderDaemonConfigurationLoader.Validate(configuration, "dzcollector.yaml"));
        Assert.Contains("pipeline.output.mode cannot be forward", exception.Message);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DaemonService_ReportsMandatoryAdmissionFailureButAllowsOptionalProfile(bool mandatory)
    {
        using var directory = new TemporaryDirectory();
        var profileDirectory = Path.Combine(directory.Path, "profiles");
        Directory.CreateDirectory(profileDirectory);
        var configPath = Path.Combine(directory.Path, "dzagent.yaml");
        File.WriteAllText(configPath, $"""
            id: test-agent
            profilesPath: {JsonSerializer.Serialize(profileDirectory)}
            pipeline:
              input:
                mode: profiles
              filter:
                mode: profiles
              output:
                mode: console
            buffer:
              path: ./buffer
            forwarder:
              endpoints:
                - host: 127.0.0.1
                  port: 6514
            """);
        // Admission runs before the syslog file is opened, so the fixture
        // does not depend on host log files or on a listening network port.
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "portable";
        File.WriteAllText(Path.Combine(profileDirectory, "invalid.yaml"), $"""
            id: invalid-admission
            name: Invalid production query
            mandatory: {(mandatory ? "true" : "false")}
            resource:
              platform: {platform}
              family: syslog
            filter:
              query: EventLog | limit 1
            """);

        using var service = new ForwarderDaemonService(configPath, NullLogger<ForwarderDaemonService>.Instance);
        await service.StartAsync(TestContext.CancellationToken);
        var execution = service.ExecuteTask!;
        if (mandatory)
        {
            await Assert.ThrowsExactlyAsync<KqlQueryExecutionException>(async () =>
                await execution.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        }
        else
        {
            await execution.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
            Assert.IsTrue(execution.IsCompletedSuccessfully);
        }
    }

    [TestMethod]
    public async Task DaemonService_DisposeDoesNotDestroySinkDuringTerminalCallback()
    {
        using var directory = new TemporaryDirectory();
        var profileDirectory = Path.Combine(directory.Path, "profiles");
        Directory.CreateDirectory(profileDirectory);
        var configPath = Path.Combine(directory.Path, "dzagent.yaml");
        File.WriteAllText(configPath, $"""
            id: test-agent
            profilesPath: {JsonSerializer.Serialize(profileDirectory)}
            pipeline:
              input:
                mode: profiles
              filter:
                mode: profiles
              output:
                mode: console
            buffer:
              path: ./buffer
            forwarder:
              endpoints:
                - host: 127.0.0.1
                  port: 6514
            """);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var sink = new GatedCompletionSink(entered, release);
        var service = new ForwarderDaemonService(configPath, NullLogger<ForwarderDaemonService>.Instance) {
            OutputSinkFactory = _ => sink
        };
        await service.StartAsync(TestContext.CancellationToken);
        var execution = service.ExecuteTask!;
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            service.Dispose();
            Assert.AreEqual(0, sink.DisposeCount, "Daemon disposal destroyed the sink while its terminal callback was active.");
        }
        finally
        {
            release.Set();
            try
            {
                await execution.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
            }
            catch (OperationCanceledException) when (!TestContext.CancellationToken.IsCancellationRequested)
            {
                // Disposal requested service cancellation.
            }
        }
        Assert.AreEqual(1, sink.DisposeCount);
    }

    private sealed class GatedCompletionSink(ManualResetEventSlim entered, ManualResetEventSlim release) : IOutputWriter
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public string Name => "gated-completion";
        public void OnNext(ResourceOutputRecord value) { }
        public void OnError(Exception error) => OnCompleted();
        public void OnCompleted()
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Test completion gate was not released.");
        }
        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    public TestContext TestContext { get; set; }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dza-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}