using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.AI.Server.Internal;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk;

namespace LaunchDarkly.AI.Server
{
    /// <summary>
    /// Where the content of a resolved prompt or agent came from.
    /// </summary>
    public static class ResolvedSource
    {
        /// <summary>
        /// The linked variation was served: the code's own content runs, tracked under that variation.
        /// </summary>
        public const string Linked = "linked";

        /// <summary>
        /// Another variation was served: its prompt, model and parameters run, tracked under it.
        /// </summary>
        public const string Variation = "variation";

        /// <summary>
        /// The config is off, missing, unreachable or invalid, or the served variation cannot run: the
        /// code's own content runs and nothing is tracked.
        /// </summary>
        public const string Fallback = "fallback";
    }

    /// <summary>
    /// A prompt kept in code: either one instruction string or a list of messages. Exactly one of
    /// <see cref="Text"/> and <see cref="Messages"/> is set.
    /// </summary>
    public sealed record Prompt
    {
        /// <summary>
        /// Creates a prompt from one instruction string.
        /// </summary>
        /// <param name="text">The instructions (a system prompt).</param>
        /// <exception cref="ArgumentNullException"><paramref name="text"/> is <see langword="null"/>.</exception>
        public Prompt(string text)
        {
            Text = text ?? throw new ArgumentNullException(nameof(text));
        }

        /// <summary>
        /// Creates a prompt from a list of messages.
        /// </summary>
        /// <param name="messages">The messages.</param>
        /// <exception cref="ArgumentNullException"><paramref name="messages"/> is <see langword="null"/>.</exception>
        public Prompt(IReadOnlyList<ConfigMessage> messages)
        {
            Messages = messages ?? throw new ArgumentNullException(nameof(messages));
        }

        /// <summary>The instruction string, when the prompt is one.</summary>
        public string? Text { get; }

        /// <summary>The messages, when the prompt is a message list.</summary>
        public IReadOnlyList<ConfigMessage>? Messages { get; }
    }

    /// <summary>
    /// Arguments for <see cref="LdAi.ResolvePromptAsync(ResolvePromptArgs, CancellationToken)"/>.
    /// </summary>
    public sealed class ResolvePromptArgs
    {
        /// <summary>The AI Config key. Required.</summary>
        public string Key { get; init; } = "";

        /// <summary>The evaluation context.</summary>
        public Context Context { get; init; }

        /// <summary>
        /// The key of the variation this code is linked to, as <c>ldcli sync prompts link</c> prints it.
        /// Required. When that variation is served, the code's own content runs, even if
        /// LaunchDarkly's copy differs. Compared exactly, so a key that differs only by case is another
        /// variation.
        /// </summary>
        public string LinkedVariation { get; init; } = "";

        /// <summary>The code's prompt. Required.</summary>
        public Prompt? Prompt { get; init; }

        /// <summary>The code's model id, or <see langword="null"/>.</summary>
        public string? Model { get; init; }

        /// <summary>The code's provider name, or <see langword="null"/>.</summary>
        public string? Provider { get; init; }

        /// <summary>The code's model parameters, or <see langword="null"/>.</summary>
        public IReadOnlyDictionary<string, JsonElement>? Parameters { get; init; }

        /// <summary>
        /// Template variables for a served variation that is not the linked one. <c>ldContext</c> is
        /// added. The linked variation's content is the code's and is not rendered.
        /// </summary>
        public IReadOnlyDictionary<string, object?>? Variables { get; init; }

        /// <summary>
        /// Whether spans record prompt and completion content and the evaluated variation.
        /// <see langword="null"/> uses the <see cref="LdAi.Configure(SdkOptions)"/> default, which is on.
        /// </summary>
        public bool? CaptureContent { get; init; }
    }

    /// <summary>
    /// What <see cref="ResolvedPrompt.TrackAsync{T}(Func{CancellationToken, Task{T}}, Func{T, TrackedOutput}?, string?, CancellationToken)"/>
    /// reads from the provider's response: its token counts and its text.
    /// </summary>
    public sealed record TrackedOutput
    {
        /// <summary>
        /// The response's token counts, or <see langword="null"/>. When <see cref="TokenUsage.Total"/>
        /// is zero it is taken as input plus output.
        /// </summary>
        public TokenUsage? Usage { get; init; }

        /// <summary>The response's text, recorded on the span when content capture is on.</summary>
        public string? Text { get; init; }
    }

    /// <summary>
    /// The result of <see cref="LdAi.ResolvePromptAsync(ResolvePromptArgs, CancellationToken)"/>: what
    /// to send to the provider, and <see cref="TrackAsync{T}(Func{CancellationToken, Task{T}}, Func{T, TrackedOutput}?, string?, CancellationToken)"/>
    /// to bracket the app's own provider call.
    /// </summary>
    /// <remarks>
    /// It belongs to the request it was resolved for. Each <c>TrackAsync</c> call is its own run with its
    /// own run ID, on the same flag evaluation.
    /// </remarks>
    public sealed class ResolvedPrompt
    {
        private readonly CodeResolution _resolution;

        internal ResolvedPrompt(
            CodeResolution resolution,
            Prompt prompt,
            string? model,
            string? provider,
            IReadOnlyDictionary<string, JsonElement> parameters)
        {
            _resolution = resolution;
            Prompt = prompt;
            Model = model;
            Provider = provider;
            Parameters = parameters;
        }

        /// <summary>
        /// The prompt to send, in the same shape as the code's: the code's own prompt on the linked and
        /// fallback rows, the served variation's otherwise. A served variation that defines no prompt
        /// (no messages, and empty or missing instructions, as with classifiers only) leaves the code's
        /// prompt here.
        /// </summary>
        public Prompt Prompt { get; }

        /// <summary>The model id to send.</summary>
        public string? Model { get; }

        /// <summary>The provider name.</summary>
        public string? Provider { get; }

        /// <summary>
        /// The model parameters: the code's, with a served variation's merged over them key by key.
        /// </summary>
        public IReadOnlyDictionary<string, JsonElement> Parameters { get; }

        /// <summary>One of <see cref="ResolvedSource"/>.</summary>
        public string Source => _resolution.Source;

        /// <summary>The served variation's key, or <see langword="null"/> on the fallback row.</summary>
        public string? VariationKey => _resolution.Tracks ? _resolution.Meta?.VariationKey : null;

        /// <summary>
        /// Runs <paramref name="call"/>, the app's own provider call, as one tracked run: duration,
        /// success or error, token counts and an <c>invoke_agent</c> span with one <c>chat</c> span, all
        /// under one run ID. On the fallback row it runs the call and records nothing.
        /// </summary>
        /// <remarks>
        /// A call that throws ends the run at once as a failure: the error and duration events, never a
        /// success, and spans marked ERROR with <c>error.type</c> (the exception's type name) and
        /// <c>http.response.status_code</c> when the exception carries one. An
        /// <see cref="OperationCanceledException"/> is a cancellation: <c>error.type</c> <c>cancelled</c>
        /// and <c>launchdarkly.run.cancelled</c> on the root and the <c>chat</c> span. The exception is
        /// rethrown unchanged.
        /// <para>
        /// The core package knows no provider's response type, so token counts come only from
        /// <paramref name="describe"/>. Without it a run tracks its duration and success but no tokens,
        /// and its <c>chat</c> span records no completion; this is logged once per config key at debug.
        /// </para>
        /// </remarks>
        /// <typeparam name="T">The provider's response type.</typeparam>
        /// <param name="call">The provider call. It is given <paramref name="cancellationToken"/>.</param>
        /// <param name="describe">Reads the response's token counts and text, or <see langword="null"/>.
        /// Without it the run tracks no tokens and records no completion.</param>
        /// <param name="input">The user's input, recorded on the span when content capture is on.</param>
        /// <param name="cancellationToken">Passed to <paramref name="call"/>.</param>
        /// <returns>The call's response, unchanged.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="call"/> is <see langword="null"/>.</exception>
        public async Task<T> TrackAsync<T>(
            Func<CancellationToken, Task<T>> call,
            Func<T, TrackedOutput>? describe = null,
            string? input = null,
            CancellationToken cancellationToken = default)
        {
            if (call == null)
            {
                throw new ArgumentNullException(nameof(call));
            }

            // No framework sits between the app and its provider, so gen_ai.system is the provider, as
            // in the other SDKs, and it is the same resolved name as gen_ai.provider.name.
            var provider = Telemetry.ProviderName(Provider ?? _resolution.Config?.Provider.Name);
            var run = _resolution.Tracks
                ? CodeRun.TryStart(_resolution, provider, provider, RunModel)
                : null;
            if (run == null)
            {
                return await call(cancellationToken).ConfigureAwait(false);
            }

            var chat = run.StartChat(PromptShape.ForSpan(Prompt, input));
            T result;
            try
            {
                result = await call(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                run.FailChat(chat, e);
                run.Fail(e);
                throw;
            }

            TrackedOutput? output = null;
            if (describe == null)
            {
                CodeResolver.LogOnce(
                    LogLevel.Debug,
                    "no-describe",
                    _resolution.Key,
                    "A tracked run of AI Config \"{0}\" has no describe callback, so it tracks no tokens and records no completion.",
                    _resolution.Key);
            }
            else
            {
                try
                {
                    output = describe(result);
                }
                catch (Exception e)
                {
                    SdkLog.Logger.Warn("Could not read the usage of a tracked response: {0}", e.Message);
                }
            }

            var usage = output?.Usage;
            run.SucceedChat(chat, usage, output?.Text, null);
            run.Succeed(usage);
            return result;
        }

        private string RunModel => Model ?? _resolution.Config?.Model.Name ?? "";
    }

    /// <summary>
    /// The prompt form of code-defined prompts: <see cref="LdAi.ResolvePromptAsync(ResolvePromptArgs, CancellationToken)"/>.
    /// </summary>
    internal static class PromptResolver
    {
        internal static async Task<ResolvedPrompt> ResolveAsync(ResolvePromptArgs args, CancellationToken cancellationToken)
        {
            if (args == null)
            {
                throw new ArgumentNullException(nameof(args));
            }

            CodeResolver.Validate(args.Key, args.LinkedVariation, nameof(args));
            if (args.Prompt == null)
            {
                throw new ArgumentException("A prompt is required.", nameof(args));
            }

            var codeParameters = args.Parameters ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var resolution = await CodeResolver.ResolveAsync(args.Key, args.Context, args.LinkedVariation, args.CaptureContent, cancellationToken)
                .ConfigureAwait(false);

            ResolvedPrompt Code(CodeResolution r) => new ResolvedPrompt(r, args.Prompt, args.Model, args.Provider, codeParameters);

            if (!resolution.Tracks)
            {
                return Code(resolution);
            }

            try
            {
                var served = resolution.Config!;
                var meta = resolution.Meta!;
                if (resolution.Source == ResolvedSource.Linked)
                {
                    var servedRaw = PromptShape.As(args.Prompt, served, null, args.Key, meta.VariationKey ?? "", warn: false);
                    var promptDrift = servedRaw != null && PromptShape.Fingerprint(servedRaw) != PromptShape.Fingerprint(args.Prompt);
                    var modelDrift = args.Model != null && args.Model != served.Model.Name;
                    resolution.SetDrift(promptDrift || modelDrift);
                    return Code(resolution);
                }

                // A variation that defines no prompt (no messages, and empty or missing instructions, as
                // with classifiers only) keeps the code's prompt; its model and parameters still apply.
                // Empty instructions with messages runs the messages.
                var rendered = PromptShape.HasPrompt(served)
                    ? PromptShape.As(
                        args.Prompt,
                        served,
                        Variables.WithContext(args.Variables, args.Context),
                        args.Key,
                        meta.VariationKey ?? "",
                        warn: true) ?? args.Prompt
                    : args.Prompt;

                var parameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var entry in codeParameters)
                {
                    parameters[entry.Key] = entry.Value;
                }

                foreach (var entry in served.Model.Parameters ?? new Dictionary<string, JsonElement>())
                {
                    parameters[entry.Key] = entry.Value;
                }

                return new ResolvedPrompt(resolution, rendered, served.Model.Name, served.Provider.Name, parameters);
            }
            catch (Exception e)
            {
                return Code(resolution.Failed(e));
            }
        }
    }
}
