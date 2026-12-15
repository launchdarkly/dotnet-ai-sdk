using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.AI.Server.ExtensionsAI.Internal;
using LaunchDarkly.AI.Server.Internal;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk;
using Microsoft.Extensions.AI;

namespace LaunchDarkly.AI.Server.ExtensionsAI
{
    /// <summary>
    /// Arguments for <see cref="ChatClientResolver.ResolveChatOptionsAsync(ResolveChatOptionsArgs, CancellationToken)"/>.
    /// </summary>
    public sealed class ResolveChatOptionsArgs
    {
        /// <summary>The AI Config key. Required.</summary>
        public string Key { get; init; } = "";

        /// <summary>The evaluation context.</summary>
        public Context Context { get; init; }

        /// <summary>
        /// The key of the variation this code is linked to, as <c>ldcli sync prompts link</c> prints it.
        /// Required. When that variation is served, the code's own options and messages run, even if
        /// LaunchDarkly's copy differs. Compared exactly.
        /// </summary>
        public string LinkedVariation { get; init; } = "";

        /// <summary>
        /// The app's chat client. Required. On a tracked row the result's
        /// <see cref="ResolvedChatOptions.ChatClient"/> wraps it to track each call.
        /// </summary>
        public IChatClient? ChatClient { get; init; }

        /// <summary>
        /// The app's chat options, or <see langword="null"/>. Never changed: a served variation is applied
        /// to a copy. The code's prompt is <see cref="ChatOptions.Instructions"/> when it is set, and
        /// otherwise the system messages in <see cref="Messages"/>.
        /// </summary>
        public ChatOptions? Options { get; init; }

        /// <summary>The app's messages, or <see langword="null"/>. Never changed.</summary>
        public IReadOnlyList<ChatMessage>? Messages { get; init; }

        /// <summary>
        /// The provider the chat client reaches, or <see langword="null"/> when any provider can run. A served
        /// variation on another provider cannot run on this client, so the code's own values run, untracked.
        /// Compared ignoring case, with <c>Bedrock</c> and <c>aws.bedrock</c> the same.
        /// </summary>
        public string? Provider { get; init; }

        /// <summary>
        /// Template variables for a served variation that is not the linked one. <c>ldContext</c> is
        /// added. The linked variation's content is the code's and is not rendered.
        /// </summary>
        public IReadOnlyDictionary<string, object?>? Variables { get; init; }

        /// <summary>
        /// Whether spans record prompt and completion content, tool arguments and results, and the
        /// evaluated variation. <see langword="null"/> uses the <see cref="LdAi.Configure(SdkOptions)"/>
        /// default, which is on.
        /// </summary>
        public bool? CaptureContent { get; init; }
    }

    /// <summary>
    /// The result of <see cref="ChatClientResolver.ResolveChatOptionsAsync(ResolveChatOptionsArgs, CancellationToken)"/>:
    /// the options, messages and chat client to run with.
    /// </summary>
    public sealed class ResolvedChatOptions
    {
        internal ResolvedChatOptions(string source, string? variationKey, ChatOptions? options, IReadOnlyList<ChatMessage>? messages, IChatClient chatClient)
        {
            Source = source;
            VariationKey = variationKey;
            Options = options;
            Messages = messages;
            ChatClient = chatClient;
        }

        /// <summary>
        /// The options to send. On a tracked row, a copy of the app's options with the tools wrapped to
        /// track their calls, and with another variation's instructions, model id, parameters and tool
        /// selection applied. On the fallback row, the app's own options.
        /// </summary>
        public ChatOptions? Options { get; }

        /// <summary>
        /// The messages to send: the app's own list, or a copy when another variation's instructions
        /// replace the code's system messages.
        /// </summary>
        public IReadOnlyList<ChatMessage>? Messages { get; }

        /// <summary>
        /// The chat client to call. On a tracked row it wraps the app's client: each call, streaming or
        /// not, is one run, tracked under the served variation. On the fallback row it is the app's own client.
        /// </summary>
        public IChatClient ChatClient { get; }

        /// <summary>One of <see cref="ResolvedSource"/>.</summary>
        public string Source { get; }

        /// <summary>The served variation's key, or <see langword="null"/> on the fallback row.</summary>
        public string? VariationKey { get; }
    }

    /// <summary>
    /// Code-defined prompts for <see cref="IChatClient"/> apps: the app keeps its own chat options,
    /// messages and client, and LaunchDarkly decides per request what runs.
    /// </summary>
    public static class ChatClientResolver
    {
        /// <summary>
        /// Resolves the app's own chat options and messages against their AI Config. When the linked
        /// variation is served, the app's content runs, tracked under it. When another variation is
        /// served, its instructions, model id, parameters and tool selection are applied to a copy; one
        /// that defines no prompt (no messages, and empty or missing instructions, as with classifiers
        /// only) keeps the app's prompt.
        /// When the config is off, missing, unreachable or invalid, or the variation cannot run on this
        /// client, the app's own objects come back and nothing is tracked.
        /// </summary>
        /// <remarks>
        /// The flag is evaluated once per call. The call never throws for a LaunchDarkly condition:
        /// each one is logged once per process per config key. Call the returned
        /// <see cref="ResolvedChatOptions.ChatClient"/> with the returned options and messages; each
        /// call, streaming or not, is one run with its own run ID and one <c>chat</c> span. A tool loop
        /// inside the app's client (for example <c>UseFunctionInvocation()</c>) runs within that one call
        /// and that one span, and the wrapped tools report their calls: a tool whose name is a tool key of
        /// the served variation tracks a tool-call event, and every wrapped tool writes its span. A
        /// streaming call's tokens come from its streamed usage; time to first token is not recorded yet.
        /// </remarks>
        /// <param name="args">The config key, context, linked variation and the app's own objects.</param>
        /// <param name="cancellationToken">Cancels the wait for the client.</param>
        /// <returns>The options, messages and chat client to run with.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="args"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">The key, the linked variation or the chat client is missing.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        public static async Task<ResolvedChatOptions> ResolveChatOptionsAsync(ResolveChatOptionsArgs args, CancellationToken cancellationToken = default)
        {
            // The first statement, so a call that then fails its argument checks has still reported.
            PackageRegistration.Register();
            LdAi.ReportUsage(PackageRegistration.ResolveChatOptionsUsage, PackageInfo.Name, PackageInfo.Version);
            if (args == null)
            {
                throw new ArgumentNullException(nameof(args));
            }

            CodeResolver.Validate(args.Key, args.LinkedVariation, nameof(args));
            if (args.ChatClient == null)
            {
                throw new ArgumentException("A chat client is required.", nameof(args));
            }

            var resolution = await CodeResolver.ResolveAsync(args.Key, args.Context, args.LinkedVariation, args.CaptureContent, cancellationToken)
                .ConfigureAwait(false);
            if (!resolution.Tracks)
            {
                return Code(args);
            }

            try
            {
                return Apply(args, resolution) ?? Code(args);
            }
            catch (Exception e)
            {
                resolution.Failed(e);
                return Code(args);
            }
        }

        private static ResolvedChatOptions Code(ResolveChatOptionsArgs args) =>
            new ResolvedChatOptions(ResolvedSource.Fallback, null, args.Options, args.Messages, args.ChatClient!);

        // The tracked rows, or null when the served variation cannot run on this client.
        private static ResolvedChatOptions? Apply(ResolveChatOptionsArgs args, CodeResolution resolution)
        {
            var served = resolution.Config!;
            var variationKey = resolution.Meta!.VariationKey ?? "";
            var sentModel = ChatClientRunner.SentModelId(served);
            var codeModel = args.Options?.ModelId;
            var codeSystem = args.Messages?.Where(m => m.Role == ChatRole.System).ToList() ?? new List<ChatMessage>();
            var codeText = args.Options?.Instructions ?? (codeSystem.Count > 0 ? string.Join("\n", codeSystem.Select(m => m.Text)) : null);

            if (resolution.Source == ResolvedSource.Linked)
            {
                var servedText = PromptShape.As(new Prompt(""), served, null, args.Key, variationKey, warn: false)?.Text;
                var promptDrift = (codeText ?? "").TrimEnd() != (servedText ?? "").TrimEnd();
                var modelDrift = !string.IsNullOrEmpty(codeModel) && codeModel != served.Model.Name && codeModel != sentModel;
                resolution.SetDrift(promptDrift || modelDrift);

                var linked = args.Options?.Clone();
                if (linked?.Tools != null)
                {
                    linked.Tools = linked.Tools.Select(t => t is AIFunction f ? new TrackedFunction(f, resolution, null, IsVariationTool(served, f.Name)) : t).ToList();
                }

                return new ResolvedChatOptions(
                    resolution.Source,
                    variationKey,
                    linked,
                    args.Messages,
                    new TrackedChatClient(args.ChatClient!, resolution, string.IsNullOrEmpty(codeModel) ? sentModel : codeModel!, args.Provider ?? served.Provider.Name));
            }

            if (args.Provider != null && !string.Equals(
                    Telemetry.ProviderName(args.Provider),
                    Telemetry.ProviderName(served.Provider.Name),
                    StringComparison.OrdinalIgnoreCase))
            {
                resolution.CannotRun($"its provider \"{served.Provider.Name}\" is not the chat client's \"{args.Provider}\"");
                return null;
            }

            // A variation that defines no prompt (no messages, and empty or missing instructions, as
            // with classifiers only) keeps the code's instructions and messages; its model, parameters
            // and tools still apply. Empty instructions with messages runs the messages.
            var rendered = PromptShape.HasPrompt(served)
                ? PromptShape.As(
                    new Prompt(""),
                    served,
                    Variables.WithContext(args.Variables, args.Context),
                    args.Key,
                    variationKey,
                    warn: true)?.Text
                : null;

            var options = args.Options?.Clone() ?? new ChatOptions();
            options.ModelId = sentModel;
            ChatOptionsBuilder.ApplyParameters(options, served.Model.Parameters);
            options.Tools = SelectTools(args.Options?.Tools, served, resolution, variationKey);

            var messages = args.Messages;
            if (rendered == null)
            {
                // The code's prompt stays as it is.
            }
            else if (args.Options?.Instructions == null && codeSystem.Count > 0)
            {
                // The rendered text takes the first system message's place; the others are dropped
                // where they are, so every other message keeps its position.
                var copy = new List<ChatMessage>();
                var replaced = false;
                foreach (var message in args.Messages!)
                {
                    if (message.Role != ChatRole.System)
                    {
                        copy.Add(message);
                    }
                    else if (!replaced)
                    {
                        copy.Add(new ChatMessage(ChatRole.System, rendered));
                        replaced = true;
                    }
                }

                messages = copy;
            }
            else
            {
                options.Instructions = rendered;
            }

            return new ResolvedChatOptions(
                resolution.Source,
                variationKey,
                options,
                messages,
                new TrackedChatClient(args.ChatClient!, resolution, sentModel, served.Provider.Name));
        }

        // Whether a code tool's name is a tool key of the served variation, so its calls are tracked
        // under that key. Tools are offered and routed by their config key, never their name field.
        private static bool IsVariationTool(AiConfig served, string name) =>
            served.Tools != null && served.Tools.ContainsKey(name);

        // The variation's tools, when it has a tools field, select the code's function tools by name and
        // replace their descriptions; other tools (hosted tools) stay. A variation tool with no code tool
        // is dropped with one warning. Without a tools field the code's tools are unchanged.
        private static IList<AITool>? SelectTools(IList<AITool>? codeTools, AiConfig served, CodeResolution resolution, string variationKey)
        {
            if (codeTools == null && served.Tools == null)
            {
                return null;
            }

            var selected = new List<AITool>();
            foreach (var tool in codeTools ?? new List<AITool>())
            {
                if (tool is not AIFunctionDeclaration declaration)
                {
                    selected.Add(tool);
                    continue;
                }

                ToolDefinition? definition = null;
                if (served.Tools != null && !served.Tools.TryGetValue(declaration.Name, out definition))
                {
                    continue;
                }

                // A declaration the app invokes itself keeps its own description.
                selected.Add(declaration is AIFunction function
                    ? new TrackedFunction(function, resolution, definition?.Description, IsVariationTool(served, function.Name))
                    : declaration);
            }

            if (served.Tools != null)
            {
                var names = new HashSet<string>((codeTools ?? new List<AITool>()).Select(t => t.Name), StringComparer.Ordinal);
                foreach (var key in served.Tools.Keys.Where(k => !names.Contains(k)))
                {
                    CodeResolver.LogOnce(
                        LogLevel.Warn,
                        "missing-tool",
                        resolution.Key + "\0" + variationKey + "\0" + key,
                        "Variation \"{1}\" of AI Config \"{0}\" attaches the tool \"{2}\", which the code's chat options do not have; it is not offered.",
                        resolution.Key,
                        variationKey,
                        key);
                }
            }

            return selected;
        }
    }
}
