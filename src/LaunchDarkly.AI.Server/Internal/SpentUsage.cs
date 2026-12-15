using System.Collections.Generic;
using System.Threading;

namespace LaunchDarkly.AI.Server.Internal
{
    /// <summary>
    /// The usage a handler spent before it failed or was cancelled. <c>InvokeAsync</c> puts a new
    /// sink in the handler's variables for each run, under an SDK-owned key a caller's value cannot
    /// replace, and sends the token events for what the handler reported to it when the handler
    /// throws. A handler called directly gets no sink, and reporting to it does nothing.
    /// </summary>
    internal sealed class SpentUsage
    {
        private IReadOnlyDictionary<string, object?>? _raw;

        /// <summary>
        /// The raw usage last reported, in a spelling <see cref="UsageParser"/> knows, or
        /// <see langword="null"/> when none was.
        /// </summary>
        internal IReadOnlyDictionary<string, object?>? Raw => Volatile.Read(ref _raw);

        /// <summary>
        /// Reports the usage spent so far to the sink in <paramref name="variables"/>, replacing what
        /// was reported before. Does nothing when the variables hold no sink.
        /// </summary>
        /// <param name="variables">The handler's variables.</param>
        /// <param name="raw">The run's usage so far, as raw token counts.</param>
        internal static void Report(IReadOnlyDictionary<string, object?>? variables, IReadOnlyDictionary<string, object?> raw)
        {
            if (variables != null && variables.TryGetValue(Variables.LdSpentUsage, out var entry) && entry is SpentUsage sink)
            {
                Volatile.Write(ref sink._raw, raw);
            }
        }
    }
}
