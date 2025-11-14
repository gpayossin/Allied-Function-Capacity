namespace AlliedFunc.Models
{
    /// <summary>
    /// Configuração de janela de funcionamento do Power BI Embedded,
    /// espelhando o que seu portal grava na tabela "capacitytimer".
    /// </summary>
    public sealed class CapacityTimerConfig
    {
        public string Timezone { get; init; } = "America/Sao_Paulo";
        public string StartTime { get; init; } = "06:00";
        public string EndTime { get; init; } = "12:00";
        public int[] DaysActive { get; init; } = new[] { 1, 2, 3, 4, 5 };
    }
}
