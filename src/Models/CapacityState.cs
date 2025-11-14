namespace AlliedFunc.Models
{
    /// <summary>
    /// Representa o estado da capacity:
    /// - RawState     = texto bruto vindo do ARM ("Paused", "Succeeded", "Pausing"...)
    /// - IsRunning    = se consideramos a capacity ligada/ativa
    /// - IsTransition = se está em transição (pausando, retomando, escalando etc.)
    /// </summary>
    public sealed record CapacityState(string RawState, bool IsRunning, bool IsTransition)
    {
        /// <summary>
        /// Conveniência: true quando está parada de forma estável
        /// (não rodando e não em transição).
        /// </summary>
        public bool IsSuspended => !IsRunning && !IsTransition;

        public override string ToString()
            => $"{RawState} (Running={IsRunning}, Transition={IsTransition})";
    }
}
