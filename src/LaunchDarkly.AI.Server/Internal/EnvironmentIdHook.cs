using System;
using System.Collections.Immutable;
using LaunchDarkly.Sdk.Server.Hooks;

namespace LaunchDarkly.AI.Server.Internal
{
    /// <summary>
    /// Reads the LaunchDarkly environment ID from the client's own evaluations. The server SDK has
    /// no public getter for it, but it hands it to every hook in the evaluation's
    /// <see cref="EvaluationSeriesContext.EnvironmentId"/>, from the environment the client's data
    /// came from. The hook is added to every client the AI SDK builds; a client the application
    /// built (<c>InitClientAsync(ILdClient)</c>) does not have it, so its environment ID is unknown.
    /// </summary>
    internal sealed class EnvironmentIdHook : Hook
    {
        /// <summary>The hook's name, as the server SDK reports it.</summary>
        internal const string HookName = "LaunchDarkly AI SDK environment ID";

        // The capture of the evaluation the SDK is running on this thread. The client runs its hooks
        // synchronously, on the thread that calls the variation method, so each evaluation sees
        // its own capture, and an evaluation the application makes sees none.
        [ThreadStatic]
        private static Capture? _current;

        internal EnvironmentIdHook()
            : base(HookName)
        {
        }

        /// <inheritdoc/>
        public override ImmutableDictionary<string, object> BeforeEvaluation(EvaluationSeriesContext context, ImmutableDictionary<string, object> data)
        {
            var capture = _current;
            if (capture != null)
            {
                capture.EnvironmentId = context.EnvironmentId;
            }

            return data;
        }

        /// <summary>
        /// Runs one evaluation and returns the environment ID this hook saw for it.
        /// </summary>
        /// <typeparam name="T">The evaluation's result type.</typeparam>
        /// <param name="evaluate">The evaluation, a synchronous client call.</param>
        /// <param name="environmentId">The environment ID, or <see langword="null"/> when unknown.</param>
        /// <returns>The evaluation's result.</returns>
        internal static T Evaluate<T>(Func<T> evaluate, out string? environmentId)
        {
            var previous = _current;
            var capture = new Capture();
            _current = capture;
            T result;
            try
            {
                result = evaluate();
            }
            finally
            {
                _current = previous;
            }

            environmentId = string.IsNullOrEmpty(capture.EnvironmentId) ? null : capture.EnvironmentId;
            return result;
        }

        private sealed class Capture
        {
            internal string? EnvironmentId { get; set; }
        }
    }
}
