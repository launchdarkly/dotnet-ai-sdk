using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.AI.Server.Internal;
using Microsoft.Extensions.AI;

namespace LaunchDarkly.AI.Server.ExtensionsAI.Internal
{
    /// <summary>
    /// The app's chat client, wrapped so that each call on it is one tracked run of a resolved
    /// code-defined prompt: an <c>invoke_agent</c> root with one <c>chat</c> span for the call, the
    /// duration, success or error and token events, and the tool calls the wrapped tools report while
    /// the call is in flight. Disposing it does not dispose the app's client.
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

        /// <inheritdoc/>
        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var model = string.IsNullOrEmpty(options?.ModelId) ? _model : options!.ModelId!;
            var run = CodeRun.TryStart(_resolution, ChatClientRunner.GenAiSystem, _provider, model);
            if (run == null)
            {
                await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
                {
                    yield return update;
                }

                yield break;
            }

            var list = messages as IList<ChatMessage> ?? messages.ToList();
            var chat = run.StartChat(SpanPrompt(list, options), model);
            _current.Value = run;
            var updates = new List<ChatResponseUpdate>();
            var failed = false;
            var enumerator = base.GetStreamingResponseAsync(list, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    bool more;
                    try
                    {
                        more = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        failed = true;
                        run.FailChat(chat, e);
                        run.Fail(e);
                        throw;
                    }

                    if (!more)
                    {
                        break;
                    }

                    updates.Add(enumerator.Current);
                    yield return enumerator.Current;
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);

                // A stream the app stops reading early still ran: it ends as a success with the
                // usage reported so far.
                if (!failed)
                {
                    End(run, chat, updates.ToChatResponse(), model);
                }
            }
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
    /// tracked run writes an <c>execute_tool</c> span under the run's root and tracks a tool-call
    /// event keyed by the tool's name. A served variation's description replaces the tool's own; the
    /// schema and the function are the app's. Outside a tracked run it only calls the tool.
    /// </summary>
    internal sealed class TrackedFunction : DelegatingAIFunction
    {
        private readonly CodeResolution _resolution;
        private readonly string? _description;

        internal TrackedFunction(AIFunction inner, CodeResolution resolution, string? description)
            : base(inner)
        {
            _resolution = resolution;
            _description = description;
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
                run.ToolCall(Name);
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
                Telemetry.RecordError(span, e);
                throw;
            }
            finally
            {
                span?.Dispose();
            }
        }
    }
}
