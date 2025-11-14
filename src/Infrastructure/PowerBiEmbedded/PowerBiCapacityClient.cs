using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AlliedFunc.Models;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AlliedFunc.Infrastructure.PowerBiEmbedded
{
    public interface IPowerBiCapacityClient
    {
        Task<CapacityState> GetStateAsync(CancellationToken cancellationToken = default);
        Task<bool> ResumeAsync(CancellationToken cancellationToken = default);
        Task<bool> SuspendAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Cliente para controlar a Power BI Embedded capacity via ARM
    /// usando App Registration (Client Credentials).
    /// </summary>
    public sealed class PowerBiCapacityClient : IPowerBiCapacityClient
    {
        private readonly HttpClient _httpClient;
        private readonly ILogger<PowerBiCapacityClient> _logger;

        private readonly string _subscriptionId;
        private readonly string _resourceGroupName;
        private readonly string _capacityName;

        // Dados do App Registration (enterprise application)
        private readonly string _tenantId;
        private readonly string _clientId;
        private readonly string _clientSecret;

        private readonly TokenCredential _credential;

        // Versão da API ARM do Power BI Embedded
        private const string ApiVersion = "2021-01-01";

        public PowerBiCapacityClient(
            IConfiguration configuration,
            HttpClient httpClient,
            ILogger<PowerBiCapacityClient> logger)
        {
            _logger = logger;
            _httpClient = httpClient;

            if (_httpClient.BaseAddress == null)
            {
                _httpClient.BaseAddress = new Uri("https://management.azure.com/");
            }

            var section = configuration.GetSection("Embedded");

            _subscriptionId = section["SubscriptionId"]
                ?? throw new InvalidOperationException("Embedded:SubscriptionId não configurado");

            _resourceGroupName = section["ResourceGroupName"]
                ?? throw new InvalidOperationException("Embedded:ResourceGroupName não configurado");

            _capacityName = section["CapacityName"]
                ?? throw new InvalidOperationException("Embedded:CapacityName não configurado");

            _tenantId = section["TenantId"]
                ?? throw new InvalidOperationException("Embedded:TenantId não configurado");

            _clientId = section["ClientId"]
                ?? throw new InvalidOperationException("Embedded:ClientId não configurado");

            _clientSecret = section["ClientSecret"]
                ?? throw new InvalidOperationException("Embedded:ClientSecret não configurado");

            // Autenticação via App Registration (client credentials)
            _credential = new ClientSecretCredential(_tenantId, _clientId, _clientSecret);
        }

        private async Task<string> AcquireTokenAsync(CancellationToken cancellationToken)
        {
            var context = new TokenRequestContext(
                new[] { "https://management.azure.com/.default" });

            var tokenResult = await _credential.GetTokenAsync(context, cancellationToken);
            return tokenResult.Token;
        }

        private string BuildCapacityUrl(string suffix = "")
        {
            var basePath =
                $"subscriptions/{_subscriptionId}/resourceGroups/{_resourceGroupName}" +
                $"/providers/Microsoft.PowerBIDedicated/capacities/{_capacityName}";

            if (!string.IsNullOrEmpty(suffix) && !suffix.StartsWith("/"))
            {
                suffix = "/" + suffix;
            }

            return $"{basePath}{suffix}?api-version={ApiVersion}";
        }

        /// <summary>
        /// Traduz o estado bruto retornado pelo ARM para o nosso CapacityState
        /// (string + flags de running/transition).
        /// </summary>
        private static CapacityState BuildCapacityState(string rawState)
        {
            var normalized = string.IsNullOrWhiteSpace(rawState) ? "Unknown" : rawState.Trim();
            var lower = normalized.ToLowerInvariant();

            bool isRunning;
            bool isTransition;

            switch (lower)
            {
                // Estados considerados "rodando" / ativos
                case "succeeded":
                case "active":
                case "running":
                    isRunning = true;
                    isTransition = false;
                    break;

                // Estados de transição (não mandamos comando)
                case "pausing":
                case "resuming":
                case "updating":
                case "scaling":
                    isRunning = false;
                    isTransition = true;
                    break;

                // Estados parados estáveis
                case "paused":
                case "suspended":
                case "stopped":
                    isRunning = false;
                    isTransition = false;
                    break;

                // Unknown -> tratamos como transição por segurança
                case "unknown":
                    isRunning = false;
                    isTransition = true;
                    break;

                // Qualquer outro valor inesperado: conservador
                default:
                    isRunning = false;
                    isTransition = true;
                    break;
            }

            return new CapacityState(normalized, isRunning, isTransition);
        }

        public async Task<CapacityState> GetStateAsync(CancellationToken cancellationToken = default)
        {
            var token = await AcquireTokenAsync(cancellationToken);

            var request = new HttpRequestMessage(
                HttpMethod.Get,
                BuildCapacityUrl());

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogWarning(
                    "Falha ao obter estado da capacity. Status={Status} Body={Body}",
                    (int)response.StatusCode,
                    body);

                return BuildCapacityState("Unknown");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            string rawState = "Unknown";

            if (doc.RootElement.TryGetProperty("properties", out var props) &&
                props.TryGetProperty("state", out var stateElem) &&
                stateElem.ValueKind == JsonValueKind.String)
            {
                rawState = stateElem.GetString() ?? "Unknown";
            }

            return BuildCapacityState(rawState);
        }

        public Task<bool> ResumeAsync(CancellationToken cancellationToken = default)
            => SendActionAsync("resume", cancellationToken);

        public Task<bool> SuspendAsync(CancellationToken cancellationToken = default)
            => SendActionAsync("suspend", cancellationToken);

        private async Task<bool> SendActionAsync(string action, CancellationToken cancellationToken)
        {
            var token = await AcquireTokenAsync(cancellationToken);

            var request = new HttpRequestMessage(
                HttpMethod.Post,
                BuildCapacityUrl(action));

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "Ação {Action} enviada com sucesso para a capacity {CapacityName}. Status={Status}",
                    action,
                    _capacityName,
                    (int)response.StatusCode);

                return true;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            _logger.LogWarning(
                "Falha ao executar ação {Action} na capacity {CapacityName}. Status={Status} Body={Body}",
                action,
                _capacityName,
                (int)response.StatusCode,
                body);

            return false;
        }
    }
}
