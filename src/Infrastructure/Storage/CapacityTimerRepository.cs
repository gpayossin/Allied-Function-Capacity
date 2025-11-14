using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AlliedFunc.Models;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AlliedFunc.Infrastructure.Storage
{
    public interface ICapacityTimerRepository
    {
        Task<CapacityTimerConfig?> GetConfigAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// Lê a configuração de janela (timezone, horários, dias) da tabela "capacitytimer".
    /// </summary>
    public sealed class CapacityTimerRepository : ICapacityTimerRepository
    {
        private readonly ILogger<CapacityTimerRepository> _logger;
        private readonly string _connectionString;
        private readonly string _tableName;

        private const string PartitionKey = "config";
        private const string RowKey = "default";

        public CapacityTimerRepository(IConfiguration configuration, ILogger<CapacityTimerRepository> logger)
        {
            _logger = logger;
            _connectionString = configuration["Storage:ConnectionString"]
                ?? throw new InvalidOperationException("Storage:ConnectionString não configurado.");
            _tableName = configuration["Storage:CapacityTimerTableName"] ?? "capacitytimer";
        }

        public async Task<CapacityTimerConfig?> GetConfigAsync(CancellationToken ct = default)
        {
            try
            {
                var table = new TableClient(_connectionString, _tableName);
                var res = await table.GetEntityIfExistsAsync<TableEntity>(PartitionKey, RowKey, cancellationToken: ct);
                if (!res.HasValue)
                {
                    _logger.LogWarning("Registro (PartitionKey={PartitionKey}, RowKey={RowKey}) não encontrado na tabela {Table}.",
                        PartitionKey, RowKey, _tableName);
                    return null;
                }

                var e = res.Value;

                var tz = e.GetString("Timezone") ?? "America/Sao_Paulo";
                var st = e.GetString("StartTime") ?? "06:00";
                var et = e.GetString("EndTime") ?? "12:00";
                var daysStr = e.GetString("DaysActive") ?? "1,2,3,4,5";

                var days = daysStr
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.TryParse(s, out var n) ? n : (int?)null)
                    .Where(n => n.HasValue)
                    .Select(n => n!.Value)
                    .ToArray();

                if (days.Length == 0)
                {
                    days = new[] { 1, 2, 3, 4, 5 };
                }

                return new CapacityTimerConfig
                {
                    Timezone = tz,
                    StartTime = st,
                    EndTime = et,
                    DaysActive = days
                };
            }
            catch (RequestFailedException ex)
            {
                _logger.LogError(ex, "Erro ao ler configuração da tabela {Table}.", _tableName);
                return null;
            }
        }
    }
}
