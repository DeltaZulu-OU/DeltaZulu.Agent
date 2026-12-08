using DeltaZulu.Agent.Daemon;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Outputs.Forwarder;
using Microsoft.Data.Sqlite;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class SqliteMetricsStateWriterTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void HealthObservation_DoesNotSubstituteBufferAcceptanceForSourceReadEvidence(bool sourceEvidenceAvailable)
    {
        var directory = Directory.CreateTempSubdirectory("dz-metrics-test-");
        var path = Path.Combine(directory.FullName, "metrics.db");
        var connectionString = new SqliteConnectionStringBuilder {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        try
        {
            using var writer = new SqliteMetricsStateWriter(path);
            var fields = new Dictionary<string, object?> {
                ["bufferState"] = "Healthy",
                ["recordsAcceptedTotal"] = 2L,
                ["transportIsRunning"] = true
            };
            var eventTime = DateTimeOffset.Parse("2026-01-15T08:09:10+00:00");
            if (sourceEvidenceAvailable)
            {
                fields["recordsReadTotal"] = 3L;
                fields["lastEventUtc"] = eventTime;
            }

            writer.OnNext(new ResourceOutputRecord {
                Metadata = new Dictionary<string, object?> {
                    ["recordKind"] = ForwarderHealthObservation.RecordKind,
                    ["observedAt"] = eventTime.AddMinutes(1)
                },
                Event = fields
            });

            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT records_read_total, last_event_utc FROM pipeline_summary WHERE id = 1";
            using var reader = command.ExecuteReader();
            Assert.IsTrue(reader.Read());
            if (sourceEvidenceAvailable)
            {
                Assert.AreEqual(3L, reader.GetInt64(0));
                Assert.AreEqual(eventTime.ToString("O"), reader.GetString(1));
            }
            else
            {
                Assert.IsTrue(reader.IsDBNull(0));
                Assert.IsTrue(reader.IsDBNull(1));
            }
        }
        finally
        {
            using var pool = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(pool);
            directory.Delete(recursive: true);
        }
    }
}
