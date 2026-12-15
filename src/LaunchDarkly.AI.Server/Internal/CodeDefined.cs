using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk;
using LaunchDarkly.Sdk.Server.Interfaces;

namespace LaunchDarkly.AI.Server.Internal
{
    /// <summary>
    /// What a code-defined resolve call decided for one request: the served variation and whether it
    /// is the linked one, or the fallback to the code's own values. Shared by every resolve form.
    /// </summary>
    internal sealed class CodeResolution
    {
        private CodeResolution(
            string source,
            string key,
            Context context,
            ILdClient? client,
            AiConfig? config,
            VariationMeta? meta,
            LdValue value,
            bool captureContent,
            string? environmentId)
        {
            Source = source;
            Key = key;
            Context = context;
            Client = client;
            Config = config;
            Meta = meta;
            Value = value;
            CaptureContent = captureContent;
            EnvironmentId = environmentId;
        }

        /// <summary>One of <see cref="ResolvedSource"/>.</summary>
        internal string Source { get; }

        /// <summary>Whether runs on this resolution are tracked: the linked or another variation was served.</summary>
        internal bool Tracks => Source != ResolvedSource.Fallback;

        /// <summary>The AI Config key.</summary>
        internal string Key { get; }

        /// <summary>The evaluation context.</summary>
        internal Context Context { get; }

        /// <summary>The LaunchDarkly client, when one was reached.</summary>
        internal ILdClient? Client { get; }

        /// <summary>The served variation, on a tracked resolution.</summary>
        internal AiConfig? Config { get; }

        /// <summary>The served variation's metadata, on a tracked resolution.</summary>
        internal VariationMeta? Meta { get; }

        /// <summary>The evaluated flag value.</summary>
        internal LdValue Value { get; }

        /// <summary>The effective content-capture setting.</summary>
        internal bool CaptureContent { get; }

        /// <summary>
        /// The environment ID the client handed its hooks for this evaluation, or <see langword="null"/>
        /// when unknown.
        /// </summary>
        internal string? EnvironmentId { get; }

        /// <summary>
        /// Whether the code's prompt or model differs from the linked variation's served copy. Only set
        /// on the linked row; never chooses content.
        /// </summary>
        internal bool Drift { get; private set; }

        internal static CodeResolution Fallback(string key, Context context, bool captureContent, ILdClient? client = null) =>
            new CodeResolution(ResolvedSource.Fallback, key, context, client, null, null, LdValue.Null, captureContent, null);

        internal static CodeResolution Served(
            string source,
            string key,
            Context context,
            ILdClient client,
            AiConfig config,
            VariationMeta meta,
            LdValue value,
            bool captureContent,
            string? environmentId) =>
            new CodeResolution(source, key, context, client, config, meta, value, captureContent, environmentId);

        /// <summary>
        /// Records drift on the linked row, and logs it at info once per variation version.
        /// </summary>
        /// <param name="differs">Whether the code's values differ from the served ones.</param>
        internal void SetDrift(bool differs)
        {
            Drift = differs;
            if (!differs)
            {
                return;
            }

            var variation = Meta?.VariationKey ?? "";
            var version = Meta?.Version ?? 1;
            CodeResolver.LogOnce(
                LogLevel.Info,
                "drift",
                Key + "\0" + variation + "\0" + version,
                "The code linked to AI Config \"{0}\" differs from variation \"{1}\" (version {2}) in LaunchDarkly. The code's version runs; run ldcli sync to update LaunchDarkly.",
                Key,
                variation,
                version);
        }

        /// <summary>
        /// The fallback for a served variation the code cannot run, logged at warning once per variation key.
        /// </summary>
        /// <param name="reason">Why it cannot run.</param>
        /// <returns>The fallback resolution.</returns>
        internal CodeResolution CannotRun(string reason)
        {
            var variation = Meta?.VariationKey ?? "";
            CodeResolver.LogOnce(
                LogLevel.Warn,
                "cannot-run",
                Key + "\0" + variation,
                "The AI Config \"{0}\" served variation \"{1}\", which this code cannot run: {2}. The code's own values run, untracked.",
                Key,
                variation,
                reason);
            return Fallback(Key, Context, CaptureContent, Client);
        }

        /// <summary>
        /// The fallback for a failure in the SDK itself while mapping or attaching, logged at error once
        /// per config key.
        /// </summary>
        /// <param name="error">The failure.</param>
        /// <returns>The fallback resolution.</returns>
        internal CodeResolution Failed(Exception error)
        {
            CodeResolver.LogOnce(
                LogLevel.Error,
                "sdk-failure",
                Key,
                "Could not apply the AI Config \"{0}\" to the code's values; the code's own values run, untracked: {1}",
                Key,
                error);
            return Fallback(Key, Context, CaptureContent, Client);
        }
    }

    /// <summary>
    /// Evaluates an AI Config for a code-defined prompt or agent and decides what runs (the behavior
    /// table): never throws for a LaunchDarkly condition, and logs each condition once per process
    /// per config key.
    /// </summary>
    internal static class CodeResolver
    {
        private const string OnceScope = "code-defined:";

        /// <summary>
        /// Checks the arguments every resolve form requires.
        /// </summary>
        /// <exception cref="ArgumentException">The key or the linked variation is empty.</exception>
        internal static void Validate(string? key, string? linkedVariation, string paramName)
        {
            if (string.IsNullOrEmpty(key))
            {
                throw new ArgumentException("An AI Config key is required.", paramName);
            }

            if (string.IsNullOrEmpty(linkedVariation))
            {
                throw new ArgumentException(
                    "A linked variation key is required: the key of the variation this code is linked to.",
                    paramName);
            }
        }

        /// <summary>
        /// Evaluates the flag once, with the detail method, and classifies the result.
        /// </summary>
        /// <param name="key">The AI Config key.</param>
        /// <param name="context">The evaluation context.</param>
        /// <param name="linkedVariation">The linked variation key.</param>
        /// <param name="captureContent">The call's content-capture setting, or <see langword="null"/>.</param>
        /// <param name="cancellationToken">Cancels the wait for the client.</param>
        /// <returns>The resolution.</returns>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        internal static async Task<CodeResolution> ResolveAsync(
            string key,
            Context context,
            string linkedVariation,
            bool? captureContent,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var capture = captureContent ?? SdkState.CaptureContentDefault;
            ILdClient client;
            try
            {
                client = await Lifecycle.GetLdClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                return Unreachable(key, context, capture, e.Message);
            }

            EvaluationDetail<LdValue> detail;
            string? environmentId;
            try
            {
                if (!client.Initialized)
                {
                    return Unreachable(key, context, capture, "the LaunchDarkly client is not initialized");
                }

                // Through the SDK's hook, so the run's spans carry the environment ID, as InvokeAsync's do.
                detail = EnvironmentIdHook.Evaluate(() => client.JsonVariationDetail(key, context, LdValue.Null), out environmentId);
            }
            catch (Exception e)
            {
                return Unreachable(key, context, capture, e.Message);
            }

            if (detail.Reason.Kind == EvaluationReasonKind.Error && detail.Reason.ErrorKind == EvaluationErrorKind.ClientNotReady)
            {
                return Unreachable(key, context, capture, "the LaunchDarkly client is not ready");
            }

            AiConfig config;
            VariationMeta meta;
            try
            {
                (config, meta) = ConfigParser.Parse(key, detail.Value);
            }
            catch (AiConfigNotFoundException)
            {
                LogOnce(LogLevel.Warn, "missing", key, "No AI Config variation was found for \"{0}\"; the code's own values run, untracked.", key);
                return CodeResolution.Fallback(key, context, capture, client);
            }
            catch (AiConfigDisabledException)
            {
                LogOnce(LogLevel.Info, "disabled", key, "The AI Config \"{0}\" is turned off for this context; the code's own values run, untracked.", key);
                return CodeResolution.Fallback(key, context, capture, client);
            }
            catch (Exception e)
            {
                LogOnce(LogLevel.Warn, "invalid", key, "The AI Config \"{0}\" is not valid; the code's own values run, untracked: {1}", key, e.Message);
                return CodeResolution.Fallback(key, context, capture, client);
            }

            // The linked variation is the code's unless LaunchDarkly says it owns it: only an explicit
            // managedInCode false (a detached or never-synced variation) hands it to LaunchDarkly, and
            // it then runs as another variation. Read from this evaluation, never cached.
            var source = ResolvedSource.Variation;
            if (string.Equals(meta.VariationKey, linkedVariation, StringComparison.Ordinal))
            {
                if (meta.ManagedInCode == false)
                {
                    var version = meta.Version ?? 1;
                    LogOnce(
                        LogLevel.Info,
                        "launchdarkly-owned",
                        key + "\0" + meta.VariationKey + "\0" + version,
                        "Variation \"{1}\" (version {2}) of AI Config \"{0}\" is owned by LaunchDarkly, not code; LaunchDarkly's content runs.",
                        key,
                        meta.VariationKey,
                        version);
                }
                else
                {
                    source = ResolvedSource.Linked;
                }
            }

            return CodeResolution.Served(source, key, context, client, config, meta, detail.Value, capture, environmentId);
        }

        /// <summary>
        /// Logs a message the first time <paramref name="condition"/> happens for <paramref name="onceKey"/>
        /// in this process. Never throws.
        /// </summary>
        internal static void LogOnce(LogLevel level, string condition, string onceKey, string format, params object?[] args)
        {
            try
            {
                if (!OnceKeys.TryClaim(OnceScope + condition, onceKey))
                {
                    return;
                }

                var logger = SdkLog.Logger;
                var text = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args);
                switch (level)
                {
                    case LogLevel.Debug:
                        logger.Debug("{0}", text);
                        break;
                    case LogLevel.Info:
                        logger.Info("{0}", text);
                        break;
                    case LogLevel.Warn:
                        logger.Warn("{0}", text);
                        break;
                    default:
                        logger.Error("{0}", text);
                        break;
                }
            }
            catch (Exception)
            {
                // A log line never fails the call that asked for it.
            }
        }

        private static CodeResolution Unreachable(string key, Context context, bool capture, string reason)
        {
            LogOnce(LogLevel.Warn, "unreachable", key, "LaunchDarkly is unreachable for AI Config \"{0}\"; the code's own values run, untracked: {1}", key, reason);
            return CodeResolution.Fallback(key, context, capture);
        }
    }

    /// <summary>
    /// Converts between the two prompt shapes, and fingerprints a prompt for the drift signal.
    /// </summary>
    internal static class PromptShape
    {
        /// <summary>
        /// The served variation's prompt in the shape of <paramref name="code"/>: system messages are
        /// joined with a newline into one instruction string (other messages are dropped, with one
        /// warning per config key and variation key), and an instruction string becomes one system
        /// message.
        /// </summary>
        /// <param name="code">The code's prompt, whose shape the result takes.</param>
        /// <param name="served">The served variation.</param>
        /// <param name="variables">Variables to render with, or <see langword="null"/> to leave the template as written.</param>
        /// <param name="key">The AI Config key, for the warning.</param>
        /// <param name="variationKey">The variation key, for the warning.</param>
        /// <param name="warn">Whether to warn about dropped messages.</param>
        /// <returns>The prompt, or <see langword="null"/> when the variation has neither instructions nor messages.</returns>
        internal static Prompt? As(
            Prompt code,
            AiConfig served,
            IReadOnlyDictionary<string, object?>? variables,
            string key,
            string variationKey,
            bool warn)
        {
            string Render(string text) => variables == null ? text : Template.Render(text, variables);

            if (served.Messages != null && served.Messages.Count > 0)
            {
                if (code.Text == null)
                {
                    return new Prompt(served.Messages.Select(m => new ConfigMessage(m.Role, Render(m.Content))).ToList());
                }

                if (warn && served.Messages.Any(m => m.Role != MessageRoles.System))
                {
                    CodeResolver.LogOnce(
                        LogLevel.Warn,
                        "dropped-messages",
                        key + "\0" + variationKey,
                        "Variation \"{1}\" of AI Config \"{0}\" has non-system messages, which an instruction string cannot hold; they are dropped.",
                        key,
                        variationKey);
                }

                return new Prompt(Render(SystemText(served.Messages)));
            }

            if (served.Instructions == null)
            {
                return null;
            }

            var instructions = Render(served.Instructions);
            return code.Text != null
                ? new Prompt(instructions)
                : new Prompt(new List<ConfigMessage> { new ConfigMessage(MessageRoles.System, instructions) });
        }

        /// <summary>
        /// Whether the served variation defines a prompt: a non-empty messages list, or non-empty
        /// instructions. A variation with no messages and empty or missing instructions (one with
        /// classifiers only, for example) leaves the code's prompt in place; empty instructions with
        /// messages runs the messages.
        /// </summary>
        internal static bool HasPrompt(AiConfig served) =>
            (served.Messages != null && served.Messages.Count > 0) || !string.IsNullOrEmpty(served.Instructions);

        /// <summary>The system messages' content, joined with a newline.</summary>
        internal static string SystemText(IEnumerable<ConfigMessage> messages) =>
            string.Join("\n", messages.Where(m => m.Role == MessageRoles.System).Select(m => m.Content));

        /// <summary>
        /// The text the drift signal compares: the prompt with trailing whitespace trimmed from each part.
        /// </summary>
        internal static string Fingerprint(Prompt prompt) =>
            prompt.Text != null
                ? prompt.Text.TrimEnd()
                : string.Join("\n", prompt.Messages!.Select(m => m.Role + "\u0000" + m.Content.TrimEnd()));

        /// <summary>The prompt as (role, text) for a span, with the user's input last when given.</summary>
        internal static IReadOnlyList<(string Role, string Text)> ForSpan(Prompt prompt, string? input)
        {
            var list = new List<(string Role, string Text)>();
            if (prompt.Text != null)
            {
                list.Add((MessageRoles.System, prompt.Text));
            }
            else
            {
                list.AddRange(prompt.Messages!.Select(m => (m.Role, m.Content)));
            }

            if (input != null)
            {
                list.Add((MessageRoles.User, input));
            }

            return list;
        }
    }

    /// <summary>
    /// One tracked run of a code-defined prompt or agent: a new run ID, the <c>invoke_agent</c> root
    /// span, the duration, success or error and token events, and tool-call events. Every member
    /// catches its own failures: tracking never fails the run, and a run is ended once.
    /// </summary>
    internal sealed class CodeRun
    {
        private readonly CodeResolution _resolution;
        private readonly Stopwatch _stopwatch;
        private readonly string _system;
        private readonly string _provider;
        private readonly string _model;
        private int _ended;

        private CodeRun(CodeResolution resolution, TrackData data, Activity? root, string system, string provider, string model)
        {
            _resolution = resolution;
            Data = data;
            Root = root;
            _system = system;
            _provider = provider;
            _model = model;
            _stopwatch = Stopwatch.StartNew();
        }

        /// <summary>The run's tracking data.</summary>
        internal TrackData Data { get; }

        /// <summary>The run's root span, or <see langword="null"/> when nothing listens.</summary>
        internal Activity? Root { get; }

        /// <summary>The resolution this run belongs to.</summary>
        internal CodeResolution Resolution => _resolution;

        /// <summary>Whether spans record content.</summary>
        internal bool CaptureContent => _resolution.CaptureContent;

        /// <summary>
        /// Starts a run on a tracked resolution. Returns <see langword="null"/> when the resolution does
        /// not track or the run could not start, in which case the caller runs untracked.
        /// </summary>
        /// <param name="resolution">The resolution.</param>
        /// <param name="system">The <c>gen_ai.system</c> value.</param>
        /// <param name="provider">The provider name, or <see langword="null"/>.</param>
        /// <param name="model">The model id the run sends.</param>
        /// <returns>The run, or <see langword="null"/>.</returns>
        internal static CodeRun? TryStart(CodeResolution resolution, string system, string? provider, string model)
        {
            if (!resolution.Tracks)
            {
                return null;
            }

            try
            {
                SdkState.MarkInvoked();
                var config = resolution.Config!;
                var data = InvokeTracking.CreateTrackData(config, resolution.Meta!) with { EnvironmentId = resolution.EnvironmentId };
                var providerName = Telemetry.ProviderName(provider ?? config.Provider.Name);
                var root = Telemetry.StartInvokeAgent(system, providerName, model);
                Telemetry.SetConfigAttributes(
                    root,
                    Variables.WithContext(
                        null,
                        resolution.Context,
                        data,
                        resolution.CaptureContent ? ConfigParser.ToJsonElement(resolution.Value) : null),
                    resolution.CaptureContent);
                if (resolution.Drift)
                {
                    root?.SetTag("launchdarkly.code.drift", true);
                }

                if (config.JudgeConfiguration != null)
                {
                    JudgeWarning.WarnOnce(resolution.Key);
                }

                return new CodeRun(resolution, data, root, system, providerName, model);
            }
            catch (Exception e)
            {
                SdkLog.Logger.Warn("Could not start tracking a run of AI Config \"{0}\": {1}", resolution.Key, e.Message);
                return null;
            }
        }

        /// <summary>Starts the <c>chat</c> span of one model call, recording the prompt when capture is on.</summary>
        internal Activity? StartChat(IReadOnlyList<(string Role, string Text)> prompt, string? model = null)
        {
            try
            {
                var chat = Telemetry.StartChat(Root, _system, _provider, model ?? _model);
                Telemetry.SetPromptContent(chat, CaptureContent, prompt);
                return chat;
            }
            catch (Exception e)
            {
                SdkLog.Logger.Debug("Could not start a chat span: {0}", e.Message);
                return null;
            }
        }

        /// <summary>Ends a <c>chat</c> span as a success.</summary>
        internal void SucceedChat(Activity? chat, TokenUsage? usage, string? text, string? responseModel, string[]? finishReasons = null)
        {
            if (chat == null)
            {
                return;
            }

            try
            {
                chat.SetTag("gen_ai.response.model", responseModel ?? _model);
                if (finishReasons != null)
                {
                    chat.SetTag("gen_ai.response.finish_reasons", finishReasons);
                }

                Telemetry.SetUsage(chat, Normalize(usage) ?? new TokenUsage());
                if (text != null)
                {
                    Telemetry.SetCompletionContent(chat, CaptureContent, text);
                }

                Telemetry.SetOk(chat);
            }
            catch (Exception e)
            {
                SdkLog.Logger.Debug("Could not end a chat span: {0}", e.Message);
            }
            finally
            {
                chat.Dispose();
            }
        }

        /// <summary>Ends a <c>chat</c> span as a failure.</summary>
        internal void FailChat(Activity? chat, Exception error)
        {
            if (chat == null)
            {
                return;
            }

            try
            {
                RunFailure.Record(chat, error);
            }
            finally
            {
                chat.Dispose();
            }
        }

        /// <summary>
        /// Ends a <c>chat</c> span that a cancellation ended without an exception, such as a stream the
        /// caller stopped reading: ERROR, <c>error.type</c> <c>cancelled</c> and
        /// <c>launchdarkly.run.cancelled</c>.
        /// </summary>
        internal void CancelChat(Activity? chat, TokenUsage? usage, bool abandoned)
        {
            if (chat == null)
            {
                return;
            }

            try
            {
                var normalized = Normalize(usage);
                if (normalized != null)
                {
                    Telemetry.SetUsage(chat, normalized);
                }

                RunFailure.RecordCancelled(chat, abandoned);
            }
            catch (Exception e)
            {
                SdkLog.Logger.Debug("Could not end a chat span: {0}", e.Message);
            }
            finally
            {
                chat.Dispose();
            }
        }

        /// <summary>Tracks one tool call under the run's tracking data.</summary>
        internal void ToolCall(string toolKey) => InvokeTracking.TrackToolCall(_resolution.Client!, _resolution.Context, Data, toolKey);

        /// <summary>Ends the run as a success: duration, success and token counts above zero.</summary>
        internal void Succeed(TokenUsage? usage)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0)
            {
                return;
            }

            try
            {
                var normalized = Normalize(usage);
                if (normalized != null)
                {
                    Telemetry.SetUsage(Root, normalized);
                }

                Telemetry.SetOk(Root);
                Root?.Dispose();
                InvokeTracking.TrackSuccess(_resolution.Client!, _resolution.Context, Data, _stopwatch.Elapsed, normalized ?? new TokenUsage());
            }
            catch (Exception e)
            {
                SdkLog.Logger.Warn("Could not track a run of AI Config \"{0}\": {1}", _resolution.Key, e.Message);
            }
        }

        /// <summary>
        /// Ends the run as a failure: the error and duration events, then the token counts above zero
        /// for the usage it spent before it ended. The root carries that usage, ERROR, <c>error.type</c>
        /// (<c>cancelled</c> for a cancellation, with <c>launchdarkly.run.cancelled</c>) and
        /// <c>http.response.status_code</c> when the error has one. Never sends a success.
        /// </summary>
        /// <param name="error">The failure.</param>
        /// <param name="spent">The usage spent before the failure, or <see langword="null"/>.</param>
        internal void Fail(Exception error, TokenUsage? spent = null) => End(error, spent, abandoned: false);

        /// <summary>
        /// Ends the run as cancelled with no exception, for a stream the caller stopped reading before
        /// its end: as <see cref="Fail"/>, with <c>launchdarkly.stream.abandoned</c> on the root.
        /// </summary>
        /// <param name="spent">The usage the stream reported before it was abandoned.</param>
        internal void Abandon(TokenUsage? spent) => End(null, spent, abandoned: true);

        private void End(Exception? error, TokenUsage? spent, bool abandoned)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0)
            {
                return;
            }

            try
            {
                var normalized = Normalize(spent);
                if (normalized != null)
                {
                    Telemetry.SetUsage(Root, normalized);
                }

                if (error != null)
                {
                    RunFailure.Record(Root, error);
                }
                else
                {
                    RunFailure.RecordCancelled(Root, abandoned);
                }

                Root?.Dispose();
                InvokeTracking.TrackError(_resolution.Client!, _resolution.Context, Data, _stopwatch.Elapsed);
                InvokeTracking.TrackTokens(_resolution.Client!, _resolution.Context, Data, normalized ?? new TokenUsage());
            }
            catch (Exception e)
            {
                SdkLog.Logger.Warn("Could not track a run of AI Config \"{0}\": {1}", _resolution.Key, e.Message);
            }
        }

        // A total of zero is taken as input plus output, so a caller that set only those still tracks it.
        private static TokenUsage? Normalize(TokenUsage? usage) =>
            usage == null ? null : usage.Total == 0 ? usage with { Total = usage.Input + usage.Output } : usage;
    }
    /// <summary>
    /// How a failed or cancelled code-defined run labels the spans it ends: ERROR, the exception
    /// event, <c>error.type</c> (the exception's type name, or <c>cancelled</c> for a cancellation, with
    /// <c>launchdarkly.run.cancelled</c>) and <c>http.response.status_code</c> when the error has one.
    /// </summary>
    internal static class RunFailure
    {
        /// <summary>The <c>error.type</c> of a span a cancellation ended.</summary>
        internal const string CancelledType = "cancelled";

        /// <summary>Whether <paramref name="error"/> is a cancellation: an <see cref="OperationCanceledException"/>.</summary>
        internal static bool IsCancellation(Exception error) => error is OperationCanceledException;

        /// <summary>Records <paramref name="error"/> on a span the failure ends. Never throws.</summary>
        internal static void Record(Activity? activity, Exception error)
        {
            if (activity == null)
            {
                return;
            }

            Telemetry.RecordError(activity, error);
            try
            {
                if (IsCancellation(error))
                {
                    activity.SetTag("error.type", CancelledType);
                    activity.SetTag("launchdarkly.run.cancelled", true);
                }
                else
                {
                    activity.SetTag("error.type", error.GetType().Name);
                }

                if (StatusCode(error) is int status)
                {
                    activity.SetTag("http.response.status_code", status);
                }
            }
            catch (Exception e)
            {
                SdkLog.Logger.Debug("Could not label a failed span: {0}", e.Message);
            }
        }

        /// <summary>
        /// Marks a span that a cancellation ended without an exception. Never throws.
        /// </summary>
        /// <param name="activity">The span.</param>
        /// <param name="abandoned">Whether the caller stopped reading a stream, which adds <c>launchdarkly.stream.abandoned</c>.</param>
        internal static void RecordCancelled(Activity? activity, bool abandoned)
        {
            if (activity == null)
            {
                return;
            }

            try
            {
                activity.SetStatus(ActivityStatusCode.Error, abandoned ? "The stream was abandoned." : "The run was cancelled.");
                activity.SetTag("error.type", CancelledType);
                activity.SetTag("launchdarkly.run.cancelled", true);
                if (abandoned)
                {
                    activity.SetTag("launchdarkly.stream.abandoned", true);
                }
            }
            catch (Exception e)
            {
                SdkLog.Logger.Debug("Could not label a cancelled span: {0}", e.Message);
            }
        }

        /// <summary>
        /// The HTTP status of <paramref name="error"/> or an exception inside it, or <see langword="null"/>:
        /// a public <c>StatusCode</c> or <c>Status</c> property holding an <see cref="int"/> or an
        /// <see cref="System.Net.HttpStatusCode"/>, as on <see cref="System.Net.Http.HttpRequestException"/> (.NET 5
        /// and later), the OpenAI SDK's <c>ClientResultException</c> and Azure's <c>RequestFailedException</c>.
        /// The core package references no provider SDK, so the property is read by name.
        /// </summary>
        internal static int? StatusCode(Exception error)
        {
            var current = error;
            for (var depth = 0; current != null && depth < 4; depth++, current = current.InnerException)
            {
                foreach (var name in new[] { "StatusCode", "Status" })
                {
                    try
                    {
                        var value = current.GetType().GetProperty(name)?.GetValue(current);
                        int? status = value switch
                        {
                            int i => i,
                            System.Net.HttpStatusCode code => (int)code,
                            _ => null,
                        };
                        if (status is int s && s >= 100 && s <= 599)
                        {
                            return s;
                        }
                    }
                    catch (Exception)
                    {
                        // A property that throws has no status to give.
                    }
                }
            }

            return null;
        }
    }
}
