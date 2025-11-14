using System;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AlliedFunc.Models;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AlliedFunc.Logging
{
    public sealed class CapacityActionLogEntry
    {
        public DateTimeOffset Utc { get; init; } = DateTimeOffset.UtcNow;

        public string Type { get; init; } = "capacity.scheduler";
        public string? Timezone { get; init; }
        public string? StartTime { get; init; }
        public string? EndTime { get; init; }
        public int[]? DaysActive { get; init; }

        public bool ShouldBeOn { get; init; }

        public string? CurrentState { get; init; }
        public string Action { get; init; } = "noop"; // resume / suspend / noop

        public bool CommandSent { get; init; }
        public bool CommandSucceeded { get; init; }

        public string? ErrorMessage { get; init; }

        public string ToJsonLine()
        {
            var opts = new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };

            var raw = JsonSerializer.Serialize(this, opts);
            using var doc = JsonDocument.Parse(raw);

            var sb = new StringBuilder();
            sb.Append('{');
            bool first = true;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!first) sb.Append(", ");
                first = false;
                sb.Append('"').Append(prop.Name).Append('"').Append(": ");
                sb.Append(prop.Value.GetRawText());
            }

            sb.Append('}');
            return sb.ToString();
        }
    }

    public interface ICapacityActionLogger
    {
        Task LogAsync(
            DateTimeOffset localNow,
            CapacityTimerConfig? config,
            CapacityState? state,
            string action,
            bool shouldBeOn,
            bool commandSent,
            bool commandSucceeded,
            string? errorMessage,
            CancellationToken ct = default);
    }

    /// <summary>
    /// Logger de ações da Function, gravando em Append Blob na mesma estrutura de LogsBlob do portal.
    /// Pasta: audit-capacity-status/
    /// </summary>
    public sealed class CapacityActionLogger : ICapacityActionLogger
    {
        private readonly ILogger<CapacityActionLogger> _logger;
        private readonly BlobContainerClient _containerClient;
        private readonly string _prefix;

        // ⚠️ ALTERADO: antes era "audit-capacity"
        private const string Folder = "audit-capacity-status";

        public CapacityActionLogger(IConfiguration cfg, ILogger<CapacityActionLogger> logger)
        {
            _logger = logger;

            var section = cfg.GetSection("LogsBlob");
            var connStr = section["ConnectionString"]
                ?? throw new InvalidOperationException("LogsBlob:ConnectionString não configurado");
            var container = section["Container"] ?? "logs-allied";
            _prefix = section["Prefix"] ?? "audit";

            _containerClient = new BlobContainerClient(connStr, container);
            _containerClient.CreateIfNotExists();
        }

        public async Task LogAsync(
            DateTimeOffset localNow,
            CapacityTimerConfig? config,
            CapacityState? state,
            string action,
            bool shouldBeOn,
            bool commandSent,
            bool commandSucceeded,
            string? errorMessage,
            CancellationToken ct = default)
        {
            try
            {
                var entry = new CapacityActionLogEntry
                {
                    Utc = DateTimeOffset.UtcNow,

                    Timezone = config?.Timezone,
                    StartTime = config?.StartTime,
                    EndTime = config?.EndTime,
                    DaysActive = config?.DaysActive,

                    ShouldBeOn = shouldBeOn,
                    CurrentState = state?.RawState,
                    Action = action,
                    CommandSent = commandSent,
                    CommandSucceeded = commandSucceeded,
                    ErrorMessage = errorMessage
                };

                var ts = localNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz");
                var safeAction = (action ?? "noop").ToLowerInvariant();
                foreach (var ch in new[] { ' ', '/', '\\', ':', ';', ',', '*', '?', '"', '<', '>', '|' })
                {
                    safeAction = safeAction.Replace(ch, '_');
                }

                // ⚠️ Aqui já usa a nova pasta: audit-capacity-status
                var blobName = $"{Folder}/capacity_scheduler_{safeAction}_{ts}.jsonl";
                if (!string.IsNullOrEmpty(_prefix))
                    blobName = $"{_prefix}/{blobName}";

                var appendClient = _containerClient.GetAppendBlobClient(blobName);
                if (!await appendClient.ExistsAsync(ct))
                    await appendClient.CreateIfNotExistsAsync(cancellationToken: ct);

                var line = entry.ToJsonLine() + "\n";
                using var ms = new System.IO.MemoryStream(Encoding.UTF8.GetBytes(line));
                await appendClient.AppendBlockAsync(ms, cancellationToken: ct);

                _logger.LogInformation(
                    "[CapacityActionLogger] Logged action={Action} ShouldBeOn={ShouldBeOn} CommandSent={CommandSent} CommandSucceeded={CommandSucceeded} State={State}",
                    action, shouldBeOn, commandSent, commandSucceeded, state?.RawState ?? "(null)");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao gravar log de capacity em blob.");
            }
        }
    }
}
