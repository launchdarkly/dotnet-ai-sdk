using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.AI.Server.Internal;
using LaunchDarkly.Logging;
using Microsoft.Extensions.AI;

namespace LaunchDarkly.AI.Server.ExtensionsAI.Internal
{
    /// <summary>
    /// The app's chat client, wrapped so that each <c>GetResponseAsync</c> call on it is one tracked run
    /// of a resolved code-defined prompt: an <c>invoke_agent</c> root with one <c>chat</c> span for the
    /// call (a tool loop inside the app's client is inside that one span), the duration, success or
    /// error and token events, and the tool calls the wrapped tools report while the call is in
    /// flight. A streaming call passes through untracked. Disposing it does not dispose the app's client.
    /// </summary>
    internal sealed class TrackedChatClient : DelegatingChatClient
    {
        private static readonly AsyncLocal<CodeRun?> _current = new AsyncLocal<CodeRun?>();

        private readonly CodeResolution _resolution;
        private readonly string _model;
        private readonly string? _provider;

        internal TrackedChatClient(IChatClient inner, CodeResolution resolution, string model, string? provider)
            : base(inner)
        {
            _resolution = resolution;
            _model = model;
            _provider = provider;
        }

        /// <summary>The run in flight on this async flow, which the wrapped tools report to.</summary>
        internal static CodeRun? Current => _current.Value;

        /// <inheritdoc/>
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var model = string.IsNullOrEmpty(options?.ModelId) ? _model : options!.ModelId!;
            var run = CodeRun.TryStart(_resolution, ChatClientRunner.GenAiSystem, _provider, model);
            if (run == null)
            {
                return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            }

            var list = messages as IList<ChatMessage> ?? messages.ToList();
            var chat = run.StartChat(SpanPrompt(list, options), model);
            var previous = _current.Value;
            _current.Value = run;
            ChatResponse response;
            try
            {
                response = await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                run.FailChat(chat, e);
                run.Fail(e);
                throw;
            }
            finally
            {
                _current.Value = previous;
            }

            End(run, chat, response, model);
            return response;
        }

        /// <summary>
        /// Passes the stream through untracked: streaming is not in this package yet. Logged once per
        /// config key at info.
        /// </summary>
        /// <param name="messages">The messages.</param>
        /// <param name="options">The options.</param>
        /// <param name="cancellationToken">Cancels the stream.</param>
        /// <returns>The app's client's stream, unchanged.</returns>
        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CodeResolver.LogOnce(
                LogLevel.Info,
                "streaming",
                _resolution.Key,
                "A streaming call on the chat client resolved for AI Config \"{0}\" is not tracked: streaming is not supported yet.",
                _resolution.Key);
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }

        /// <summary>Does not dispose the app's chat client, which the app owns.</summary>
        /// <param name="disposing">Unused.</param>
        protected override void Dispose(bool disposing)
        {
        }

        private static void End(CodeRun run, System.Diagnostics.Activity? chat, ChatResponse response, string model)
        {
            TokenUsage? usage = null;
            string? text = null;
            string[]? finishReasons = null;
            try
            {
                usage = response.Usage == null ? null : ChatClientRunner.TurnUsage(response.Usage);
                text = SpanContent.Flatten(response);
                finishReasons = SpanContent.FinishReasons(response);
            }
            catch (Exception e)
            {
                SdkLog.Logger.Debug("Could not read a chat response for tracking: {0}", e.Message);
            }

            run.SucceedChat(chat, usage, text, string.IsNullOrEmpty(response.ModelId) ? model : response.ModelId, finishReasons);
            run.Succeed(usage);
        }

        // The prompt as the span records it: the options' instructions as the system turn, then the messages.
        private static IReadOnlyList<(string Role, string Text)> SpanPrompt(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            var list = new List<(string Role, string Text)>();
            if (!string.IsNullOrEmpty(options?.Instructions))
            {
                list.Add((MessageRoles.System, options!.Instructions!));
            }

            list.AddRange(PromptBuilder.ForSpan(messages));
            return list;
        }
    }

    /// <summary>
    /// A tool from the app's <see cref="ChatOptions.Tools"/>, wrapped so that a call made during a
    /// tracked run writes an <c>execute_tool</c> span under the run's root and, when the tool's name is
    /// a tool key of the served variation, tracks a tool-call event under that key. A served
    /// variation's description replaces the tool's own; the schema and the function are the app's.
    /// Outside a tracked run it only calls the tool.
    /// </summary>
    internal sealed class TrackedFunction : DelegatingAIFunction
    {
        private readonly CodeResolution _resolution;
        private readonly string? _description;
        private readonly bool _isVariationTool;

        internal TrackedFunction(AIFunction inner, CodeResolution resolution, string? description, bool isVariationTool)
            : base(inner)
        {
            _resolution = resolution;
            _description = description;
            _isVariationTool = isVariationTool;
        }

        /// <inheritdoc/>
        public override string Description => _description ?? base.Description;

        /// <inheritdoc/>
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var run = TrackedChatClient.Current;
            if (run == null || !ReferenceEquals(run.Resolution, _resolution))
            {
                return await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
            }

            System.Diagnostics.Activity? span = null;
            try
            {
                span = Telemetry.StartExecuteTool(run.Root, Name, FunctionInvokingChatClient.CurrentContext?.CallContent.CallId);
                // A tool the variation does not attach has no key in LaunchDarkly: its span is
                // written, but no tool-call event.
                if (_isVariationTool)
                {
                    run.ToolCall(Name);
                }
            }
            catch (Exception e)
            {
                SdkLog.Logger.Debug("Could not track a tool call: {0}", e.Message);
            }

            try
            {
                var result = await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
                // A function built with AIFunctionFactory returns a string as a JSON string; the span
                // records its text, as the handler records a tool's string result.
                var recorded = result is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } text
                    ? text.GetString()
                    : result;
                Telemetry.SetToolCallContent(span, run.CaptureContent, arguments, recorded);
                Telemetry.SetOk(span);
                return result;
            }
            catch (Exception e)
            {
                Telemetry.RecordToolError(span, e);
                throw;
            }
            finally
            {
                span?.Dispose();
            }
        }
    }
}
