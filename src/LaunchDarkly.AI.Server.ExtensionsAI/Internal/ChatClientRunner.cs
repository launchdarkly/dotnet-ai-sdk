using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.AI.Server.Internal;
using Microsoft.Extensions.AI;

namespace LaunchDarkly.AI.Server.ExtensionsAI.Internal
{
    /// <summary>
    /// Runs one request on a chat client: resolves the client, builds the prompt, the tools and the
    /// options, sends the turns through the tool loop under an <c>invoke_agent</c> span, and returns
    /// the visible text and the summed usage.
    /// </summary>
    internal sealed class ChatClientRunner
    {
        /// <summary>The <c>gen_ai.system</c> value of every span this handler writes.</summary>
        internal const string GenAiSystem = "microsoft.extensions.ai";

        private readonly Func<AiConfig, CancellationToken, ValueTask<IChatClient>> _resolveClient;
        private readonly IToolLoop _toolLoop;

        internal ChatClientRunner(Func<AiConfig, CancellationToken, ValueTask<IChatClient>> resolveClient, IToolLoop toolLoop)
        {
            _resolveClient = resolveClient;
            _toolLoop = toolLoop;
        }

        /// <summary>
        /// Runs <paramref name="request"/>.
        /// </summary>
        /// <param name="request">The request.</param>
        /// <param name="captureContent">The handler's effective capture setting for this run.</param>
        /// <param name="cancellationToken">Cancels the run.</param>
        /// <returns>The output text and the raw usage.</returns>
        internal async Task<HandlerResult> RunAsync(HandlerRequest request, bool captureContent, CancellationToken cancellationToken)
        {
            var config = request.Config;
            var modelId = SentModelId(config);
            var provider = Telemetry.ProviderName(config.Provider.Name);
            var variables = request.Variables ?? new Dictionary<string, object?>();

            using var root = Telemetry.StartInvokeAgent(GenAiSystem, provider, modelId);
            Telemetry.SetConfigAttributes(root, variables, captureContent);

            // The run's totals. The root writes them only when a turn reported usage: zeros there
            // would claim the run cost nothing. On a failure or cancellation they are written before
            // the error, so the spend of the turns that did finish is kept.
            var usage = new RunUsage();
            try
            {
                var invocationConfig = modelId == config.Model.Name ? config : config with { Model = config.Model with { Name = modelId } };
                var client = await _resolveClient(invocationConfig, cancellationToken).ConfigureAwait(false)
                    ?? throw new LdAiException("The chat client factory returned no chat client.");

                var tools = OfferedTools.Select(config.Tools, request.ToolHandlers);
                var options = ChatOptionsBuilder.Build(config, modelId, tools.Declarations);
                var messages = PromptBuilder.Build(config, request.UserInput, variables, request.History);

                string? responseModel = null;

                async Task<ChatResponse> TurnAsync(IList<ChatMessage> turnMessages, ChatOptions turnOptions, CancellationToken ct)
                {
                    using var chat = Telemetry.StartChat(root, GenAiSystem, provider, modelId);
                    Telemetry.SetPromptContent(chat, captureContent, PromptBuilder.ForSpan(turnMessages));
                    ChatResponse response;
                    try
                    {
                        response = await client.GetResponseAsync(turnMessages, turnOptions.Clone(), ct).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        RunFailure.Record(chat, e);
                        throw;
                    }

                    var turnUsage = TurnUsage(response.Usage);
                    usage.Add(response.Usage, turnUsage);
                    responseModel = string.IsNullOrEmpty(response.ModelId) ? modelId : response.ModelId;

                    chat?.SetTag("gen_ai.response.model", responseModel);
                    if (SpanContent.FinishReasons(response) is { } finishReasons)
                    {
                        chat?.SetTag("gen_ai.response.finish_reasons", finishReasons);
                    }

                    Telemetry.SetUsage(chat, turnUsage);
                    Telemetry.SetCompletionContent(chat, captureContent, SpanContent.Flatten(response));
                    Telemetry.SetOk(chat);
                    return response;
                }

                Task<FunctionResultContent> CallToolAsync(FunctionCallContent call, CancellationToken ct) =>
                    tools.ExecuteAsync(call, root, captureContent, ct);

                var final = await _toolLoop.RunAsync(new ToolLoopRequest(messages, options, TurnAsync, CallToolAsync), cancellationToken)
                    .ConfigureAwait(false);

                root?.SetTag("gen_ai.response.model", responseModel ?? modelId);
                usage.WriteTo(root);
                Telemetry.SetOk(root);

                return new HandlerResult
                {
                    Output = VisibleText(final),
                    Usage = usage.Raw(),
                };
            }
            catch (Exception e)
            {
                // The turns that finished before the failure or cancellation still cost tokens: the
                // root carries them, and InvokeAsync tracks them through the spent-usage sink.
                usage.WriteTo(root);
                if (usage.Reported)
                {
                    SpentUsage.Report(variables, usage.Raw());
                }

                RunFailure.Record(root, e);
                throw;
            }
        }

        /// <summary>
        /// The model id the request sends: the config's model name, with the Bedrock inference-profile
        /// prefix under a Bedrock provider.
        /// </summary>
        internal static string SentModelId(AiConfig config) =>
            BedrockModelId.IsBedrock(config.Provider.Name)
                ? BedrockModelId.Apply(config.Model.Name, config.Model.Region)
                : config.Model.Name;

        /// <summary>
        /// The visible text of a response: its text parts, concatenated. Reasoning and every other kind
        /// of content are left out, and a response with no text is empty.
        /// </summary>
        internal static string VisibleText(ChatResponse response)
        {
            var text = new StringBuilder();
            foreach (var message in response.Messages)
            {
                foreach (var part in message.Contents.OfType<TextContent>())
                {
                    text.Append(part.Text);
                }
            }

            return text.ToString();
        }

        /// <summary>
        /// One response's token counts. The chat client's input count includes cached tokens, so the
        /// cached part is split out of it rather than added on top.
        /// </summary>
        internal static TokenUsage TurnUsage(UsageDetails? usage)
        {
            if (usage == null)
            {
                return new TokenUsage();
            }

            var input = Math.Max(0, usage.InputTokenCount ?? 0);
            var cached = Math.Min(input, Math.Max(0, usage.CachedInputTokenCount ?? 0));
            var output = Math.Max(0, usage.OutputTokenCount ?? 0);
            return new TokenUsage
            {
                Input = input,
                Output = output,
                Total = input + output,
                InputDetails = usage.CachedInputTokenCount == null
                    ? null
                    : new InputTokenDetails { Uncached = input - cached, CacheRead = cached },
            };
        }

        /// <summary>
        /// The run's summed usage, and whether any turn reported usage, or a cache count, at all.
        /// The flags are counted, not derived from the totals, so a reported zero stays reported.
        /// </summary>
        private sealed class RunUsage
        {
            private long _input;
            private long _uncached;
            private long _cacheRead;
            private long _output;
            private bool _reported;
            private bool _cacheReported;

            /// <summary>Whether any turn reported usage.</summary>
            internal bool Reported => _reported;

            internal void Add(UsageDetails? reported, TokenUsage turn)
            {
                if (reported == null)
                {
                    return;
                }

                _reported = true;
                _cacheReported |= reported.CachedInputTokenCount != null;
                _input += turn.Input;
                _uncached += turn.InputDetails?.Uncached ?? turn.Input;
                _cacheRead += turn.InputDetails?.CacheRead ?? 0;
                _output += turn.Output;
            }

            // Writes nothing when no turn reported usage.
            internal void WriteTo(System.Diagnostics.Activity? root)
            {
                if (!_reported)
                {
                    return;
                }

                Telemetry.SetUsage(root, new TokenUsage
                {
                    Input = _input,
                    Output = _output,
                    Total = _input + _output,
                    InputDetails = _cacheReported ? new InputTokenDetails { Uncached = _uncached, CacheRead = _cacheRead } : null,
                });
            }

            // In the spelling the core's usage parser folds: input excludes the cache, which it adds
            // back. The cache count is kept whenever a turn reported one, zero included, so the parser
            // can tell a reported zero from an absent breakdown.
            internal IReadOnlyDictionary<string, object?> Raw()
            {
                var raw = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["input_tokens"] = _uncached,
                    ["output_tokens"] = _output,
                };
                if (_cacheReported)
                {
                    raw["cache_read_input_tokens"] = _cacheRead;
                }

                return raw;
            }
        }
    }
}
