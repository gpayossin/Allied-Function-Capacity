using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AlliedFunc.Infrastructure.Storage;          // <-- namespace correto do repositório
using Azure.Storage.Blobs;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;     // <-- HttpTrigger / HttpRequestData
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AlliedFunc.Functions
{
    /// <summary>
    /// Endpoint de health check para o Function App.
    /// Path final: /api/health
    /// </summary>
    public sealed class HealthFunction
    {
        private readonly ILogger<HealthFunction> _logger;
        private readonly ICapacityTimerRepository _capacityRepo;
        private readonly IConfiguration _configuration;

        public HealthFunction(
            ILogger<HealthFunction> logger,
            ICapacityTimerRepository capacityRepo,
            IConfiguration configuration)
        {
            _logger = logger;
            _capacityRepo = capacityRepo;
            _configuration = configuration;
        }

        [Function("Health")]
        public async Task<HttpResponseData> RunAsync(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "health")]
            HttpRequestData req,
            CancellationToken cancellationToken)
        {
            var utcNow = DateTimeOffset.UtcNow;

            bool okConfig = false;
            bool okLogs = false;

            string? cfgError = null;
            string? logsError = null;

            // ==== Check 1: Tabela capacitytimer (config do portal) ====
            try
            {
                // nome do método alinhado com o repositório que criamos antes
                var cfg = await _capacityRepo.GetConfigAsync(cancellationToken);
                if (cfg != null)
                {
                    okConfig = true;
                }
                else
                {
                    cfgError = "Configuração não encontrada na tabela capacitytimer (PartitionKey='config', RowKey='default').";
                }
            }
            catch (Exception ex)
            {
                cfgError = ex.Message;
                _logger.LogWarning(ex, "[Health] Falha ao ler configuração de capacitytimer.");
            }

            // ==== Check 2: Blob de logs (LogsBlob) ====
            try
            {
                var section = _configuration.GetSection("LogsBlob");
                var connStr = section["ConnectionString"];
                var containerName = section["Container"] ?? "logs-allied";

                if (string.IsNullOrWhiteSpace(connStr))
                {
                    logsError = "LogsBlob:ConnectionString não configurado.";
                }
                else
                {
                    var blobService = new BlobServiceClient(connStr);
                    var container = blobService.GetBlobContainerClient(containerName);
                    var exists = await container.ExistsAsync(cancellationToken);

                    if (exists.Value)
                    {
                        okLogs = true;
                    }
                    else
                    {
                        logsError = $"Container de logs '{containerName}' não existe ou não pôde ser acessado.";
                    }
                }
            }
            catch (Exception ex)
            {
                logsError = ex.Message;
                _logger.LogWarning(ex, "[Health] Falha ao verificar container de logs.");
            }

            var overallHealthy = okConfig && okLogs;
            var statusCode = overallHealthy
                ? HttpStatusCode.OK
                : HttpStatusCode.InternalServerError;

            var response = req.CreateResponse(statusCode);

            var payload = new
            {
                status = overallHealthy ? "Healthy" : "Unhealthy",
                utcNow,
                checks = new
                {
                    capacityTimerTable = new
                    {
                        ok = okConfig,
                        error = cfgError
                    },
                    logsBlob = new
                    {
                        ok = okLogs,
                        error = logsError
                    }
                }
            };

            await response.WriteAsJsonAsync(payload, cancellationToken);
            return response;
        }
    }
}
