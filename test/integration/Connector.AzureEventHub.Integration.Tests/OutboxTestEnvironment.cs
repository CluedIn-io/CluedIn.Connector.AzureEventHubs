using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Microsoft.Data.SqlClient;
using Xunit;

namespace CluedIn.Connector.AzureEventHub.Integration.Tests
{
    // Where the outbox integration tests get their SQL Server and Event Hub from.
    //
    // SQL Server: EVENTHUB_OUTBOX_SQL_CONNECTIONSTRING if set (any database the login can create tables in, e.g.
    // StreamCache); otherwise a throwaway SQL Server container started with Docker for the test run, so the SQL
    // tests run in CI without any extra set-up. Event Hub: EVENTHUB_TESTQUEUE_CONNECTIONSTRING (including
    // EntityPath).
    internal static class OutboxTestEnvironment
    {
        private const string SqlConnectionStringVariable = "EVENTHUB_OUTBOX_SQL_CONNECTIONSTRING";
        private const string EventHubConnectionStringVariable = "EVENTHUB_TESTQUEUE_CONNECTIONSTRING";
        private const string SqlServerImage = "mcr.microsoft.com/mssql/server:2022-latest";

        private static readonly Lazy<string> Sql = new(GetOrStartSqlServer, LazyThreadSafetyMode.ExecutionAndPublication);

        public static string EventHubConnectionString => Environment.GetEnvironmentVariable(EventHubConnectionStringVariable);

        // Reads the test Event Hub. In CI the test hub's own connection string can only send, so - like
        // AzureEventHubConnectorTests - read with the namespace's root key when it is set.
        public static EventHubConsumerClient CreateConsumer()
        {
            var rootConnectionString = Environment.GetEnvironmentVariable("EVENTHUB_ROOTMANAGESHAREDACCESSKEY_CONNECTIONSTRING");
            if (string.IsNullOrWhiteSpace(rootConnectionString))
            {
                return new EventHubConsumerClient(EventHubConsumerClient.DefaultConsumerGroupName, EventHubConnectionString);
            }

            var hubName = EventHubsConnectionStringProperties.Parse(EventHubConnectionString).EventHubName;
            return new EventHubConsumerClient(EventHubConsumerClient.DefaultConsumerGroupName, rootConnectionString, hubName);
        }

        public static string SqlConnectionString => Sql.Value;

        // Why the SQL tests can't run here, or null if they can.
        public static string WhySqlIsUnavailable =>
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SqlConnectionStringVariable)) || IsDockerAvailable()
                ? null
                : $"{SqlConnectionStringVariable} is not set and Docker isn't available to start a SQL Server";

        public static string WhyEventHubIsUnavailable =>
            string.IsNullOrWhiteSpace(EventHubConnectionString) ? $"{EventHubConnectionStringVariable} is not set" : null;

        private static bool IsDockerAvailable()
        {
            var hasDaemon = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOCKER_HOST")) || File.Exists("/var/run/docker.sock");
            var hasCli = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator)
                .Any(directory => File.Exists(Path.Combine(directory, "docker")) || File.Exists(Path.Combine(directory, "docker.exe")));
            return hasDaemon && hasCli;
        }

        private static string GetOrStartSqlServer()
        {
            var configured = Environment.GetEnvironmentVariable(SqlConnectionStringVariable);
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return configured;
            }

            var name = $"eventhub-outbox-tests-{Guid.NewGuid():N}";
            var password = $"Aa1!{Guid.NewGuid():N}";

            Docker($"run -d --rm --name {name} -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD={password} -p 127.0.0.1::1433 {SqlServerImage}", TimeSpan.FromMinutes(10));
            AppDomain.CurrentDomain.ProcessExit += (_, _) => TryDocker($"rm -f {name}");

            var port = Docker($"port {name} 1433", TimeSpan.FromSeconds(30)).Trim().Split('\n')[0].Split(':').Last();
            var master = new SqlConnectionStringBuilder
            {
                DataSource = $"127.0.0.1,{port}",
                UserID = "sa",
                Password = password,
                TrustServerCertificate = true,
                InitialCatalog = "master",
                ConnectTimeout = 5,
            };

            // SQL Server takes a while to accept logins after the container starts.
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (true)
            {
                try
                {
                    using var connection = new SqlConnection(master.ConnectionString);
                    connection.Open();
                    using var command = new SqlCommand("IF DB_ID('OutboxTests') IS NULL CREATE DATABASE [OutboxTests];", connection);
                    command.ExecuteNonQuery();
                    break;
                }
                catch (SqlException) when (DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(2000);
                }
            }

            master.InitialCatalog = "OutboxTests";
            return master.ConnectionString;
        }

        private static string Docker(string arguments, TimeSpan timeout)
        {
            using var process = Process.Start(new ProcessStartInfo("docker", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;

            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                process.Kill();
                throw new TimeoutException($"docker {arguments.Split(' ')[0]} took longer than {timeout}");
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"docker {arguments.Split(' ')[0]} failed ({process.ExitCode}): {error.Result}");
            }

            return output.Result;
        }

        private static void TryDocker(string arguments)
        {
            try
            {
                Docker(arguments, TimeSpan.FromSeconds(30));
            }
            catch
            {
                // Best effort; the container was started with --rm.
            }
        }
    }

    // A test that needs SQL Server (and, with NeedsEventHub, an Event Hub). Reported as skipped - on every
    // CluedIn version leg - when they aren't available, rather than returning early and showing as passed.
    public sealed class OutboxIntegrationFactAttribute : FactAttribute
    {
        public OutboxIntegrationFactAttribute(bool needsEventHub = false)
        {
            Skip = OutboxTestEnvironment.WhySqlIsUnavailable
                ?? (needsEventHub ? OutboxTestEnvironment.WhyEventHubIsUnavailable : null);
        }
    }
}
