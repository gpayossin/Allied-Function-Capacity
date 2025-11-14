using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AlliedFunc.Infrastructure.PowerBiEmbedded;
using AlliedFunc.Infrastructure.Storage;
using AlliedFunc.Logging;
using AlliedFunc.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Extensions.Timer;
using Microsoft.Extensions.Logging;

namespace AlliedFunc.Functions
{
    public sealed class CapacitySchedulerFunction
    {
        private readonly ILogger<CapacitySchedulerFunction> _logger;
        private readonly ICapacityTimerRepository _configRepo;
        private readonly IPowerBiCapacityClient _capacityClient;
        private readonly ICapacityActionLogger _actionLogger;

        public CapacitySchedulerFunction(
            ILoggerFactory loggerFactory,
            ICapacityTimerRepository configRepo,
            IPowerBiCapacityClient capacityClient,
            ICapacityActionLogger actionLogger)
        {
            _logger = loggerFactory.CreateLogger<CapacitySchedulerFunction>();
            _configRepo = configRepo;
            _capacityClient = capacityClient;
            _actionLogger = actionLogger;
        }

        [Function("CapacityScheduler")]
        public async Task RunAsync(
            [TimerTrigger("0 */1 * * * *")] TimerInfo timerInfo,
            CancellationToken cancellationToken)
        {
            _logger.LogInformation("CapacityScheduler disparado em {UtcNow} (IsPastDue={IsPastDue})",
                DateTimeOffset.UtcNow, timerInfo.IsPastDue);

            // 1) Lê config atual da tabela
            var cfg = await _configRepo.GetConfigAsync(cancellationToken);
            if (cfg == null)
            {
                _logger.LogWarning("Nenhuma configuração de capacitytimer encontrada. Abortando ciclo.");
                await _actionLogger.LogAsync(
                    localNow: DateTimeOffset.UtcNow,
                    config: null,
                    state: null,
                    action: "noop",
                    shouldBeOn: false,
                    commandSent: false,
                    commandSucceeded: false,
                    errorMessage: "Configuração não encontrada.",
                    ct: cancellationToken);
                return;
            }

            // 2) Calcula horário local no fuso configurado
            var nowUtc = DateTimeOffset.UtcNow;
            var localNow = ConvertToTimezone(nowUtc, cfg.Timezone);

            _logger.LogInformation(
                "Config encontrada: Timezone={Timezone}, Start={Start}, End={End}, Days=[{Days}]. AgoraLocal={LocalNow}",
                cfg.Timezone, cfg.StartTime, cfg.EndTime,
                string.Join(",", cfg.DaysActive ?? Array.Empty<int>()),
                localNow);

            var shouldBeOn = IsWithinWindow(localNow, cfg);

            // 3) Lê estado atual da capacidade
            var state = await _capacityClient.GetStateAsync(cancellationToken);
            if (state == null)
            {
                _logger.LogWarning("Não foi possível obter o estado atual da capacidade. Abortando ciclo.");
                await _actionLogger.LogAsync(
                    localNow,
                    cfg,
                    null,
                    action: "noop",
                    shouldBeOn: shouldBeOn,
                    commandSent: false,
                    commandSucceeded: false,
                    errorMessage: "Falha ao ler estado da capacidade.",
                    ct: cancellationToken);
                return;
            }

            _logger.LogInformation("Estado atual da capacidade: {State}", state);

            if (state.IsTransition)
            {
                _logger.LogInformation("Capacidade em estado de transição ({State}); nenhum comando será enviado.", state.RawState);
                await _actionLogger.LogAsync(
                    localNow,
                    cfg,
                    state,
                    action: "noop",
                    shouldBeOn: shouldBeOn,
                    commandSent: false,
                    commandSucceeded: true,
                    errorMessage: "Capacidade em estado de transição.",
                    ct: cancellationToken);
                return;
            }

            string action;
            bool commandSent = false;
            bool commandSucceeded = true;
            string? error = null;

            if (shouldBeOn && !state.IsRunning)
            {
                action = "resume";
                _logger.LogInformation("Janela diz que deve estar LIGADO, mas está {State}. Enviando comando RESUME...", state.RawState);
                commandSent = true;
                commandSucceeded = await _capacityClient.ResumeAsync(cancellationToken);
                if (!commandSucceeded)
                {
                    error = "Falha ao executar RESUME na capacidade.";
                    _logger.LogWarning(error);
                }
            }
            else if (!shouldBeOn && state.IsRunning)
            {
                action = "suspend";
                _logger.LogInformation("Janela diz que deve estar PAUSADO, mas está {State}. Enviando comando SUSPEND...", state.RawState);
                commandSent = true;
                commandSucceeded = await _capacityClient.SuspendAsync(cancellationToken);
                if (!commandSucceeded)
                {
                    error = "Falha ao executar SUSPEND na capacidade.";
                    _logger.LogWarning(error);
                }
            }
            else
            {
                action = "noop";
                _logger.LogInformation(
                    "Nenhuma ação necessária. ShouldBeOn={ShouldBeOn}, IsRunning={IsRunning}, State={State}",
                    shouldBeOn, state.IsRunning, state.RawState);
            }

            await _actionLogger.LogAsync(
                localNow,
                cfg,
                state,
                action: action,
                shouldBeOn: shouldBeOn,
                commandSent: commandSent,
                commandSucceeded: commandSucceeded,
                errorMessage: error,
                ct: cancellationToken);
        }

        #region Helpers de horário

        private static bool TryParseTimeToMinutes(string time, out int minutes)
        {
            minutes = 0;
            if (string.IsNullOrWhiteSpace(time)) return false;

            var parts = time.Split(':');
            if (parts.Length != 2) return false;
            if (!int.TryParse(parts[0], out var h)) return false;
            if (!int.TryParse(parts[1], out var m)) return false;
            if (h < 0 || h > 23 || m < 0 || m > 59) return false;

            minutes = h * 60 + m;
            return true;
        }

        private static DateTimeOffset ConvertToTimezone(DateTimeOffset utc, string timezoneId)
        {
            if (string.IsNullOrWhiteSpace(timezoneId))
                return utc;

            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(timezoneId);
                return TimeZoneInfo.ConvertTime(utc, tz);
            }
            catch (TimeZoneNotFoundException)
            {
                // Mapping simples para os 3 que você usa na UI
                if (string.Equals(timezoneId, "America/Sao_Paulo", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var tzBr = TimeZoneInfo.FindSystemTimeZoneById("E. South America Standard Time");
                        return TimeZoneInfo.ConvertTime(utc, tzBr);
                    }
                    catch
                    {
                        return utc;
                    }
                }

                if (string.Equals(timezoneId, "America/New_York", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var tzNy = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
                        return TimeZoneInfo.ConvertTime(utc, tzNy);
                    }
                    catch
                    {
                        return utc;
                    }
                }

                if (string.Equals(timezoneId, "UTC", StringComparison.OrdinalIgnoreCase))
                    return utc;

                return utc;
            }
        }

        private static bool IsWithinWindow(DateTimeOffset localNow, CapacityTimerConfig cfg)
        {
            if (!TryParseTimeToMinutes(cfg.StartTime, out var startMinutes)) return false;
            if (!TryParseTimeToMinutes(cfg.EndTime, out var endMinutes)) return false;
            if (endMinutes <= startMinutes) return false;

            var today = (int)localNow.DayOfWeek; // Sunday = 0, Monday = 1...
            if (cfg.DaysActive == null || !cfg.DaysActive.Contains(today))
                return false;

            var currentMinutes = localNow.Hour * 60 + localNow.Minute;
            return currentMinutes >= startMinutes && currentMinutes < endMinutes;
        }

        #endregion
    }
}
