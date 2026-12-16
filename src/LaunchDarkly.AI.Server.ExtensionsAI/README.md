# LaunchDarkly.AI.Server.ExtensionsAI

A provider for the LaunchDarkly AI SDK for .NET that runs AI Configs through any [`Microsoft.Extensions.AI`](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai) `IChatClient`: OpenAI, Azure OpenAI, Anthropic, Ollama, Amazon Bedrock and others that have an `IChatClient` adapter.

> [!CAUTION]
> **Pre-1.0 beta for testing. APIs may change before 1.0.**
> 0.x beta versions will be published to NuGet; none is published yet. Until the first release, build from source and install from a local `dotnet pack` feed.

## Install

Once a 0.x beta is published to NuGet, add it with `dotnet add package LaunchDarkly.AI.Server.ExtensionsAI` (pin the exact version: a 0.x minor release can change the API). Until then, build the packages from source (see the [repository README](https://github.com/launchdarkly/dotnet-ai-sdk#building-from-source)) and add the package from the local feed:

```bash
dotnet add package LaunchDarkly.AI.Server.ExtensionsAI --source /path/to/dotnet-ai-sdk/nupkgs
```

It brings in `LaunchDarkly.AI.Server`. Add the `IChatClient` adapter for your model provider separately; this package depends on no concrete chat client.

## `ProvidesFor`

`ChatClientHandler` serves `["*", "messages"]`: any `provider.name`, in messages mode. A variation selects it when its `_ldMeta.mode` is anything but `agent` (`messages`, `completion`, `judge` or none) and no handler that names the variation's provider exactly is passed with it. With `ChatClientHandlerOptions.Providers`, the handler serves only the providers it lists (exact, case-sensitive names, such as `"OpenAI"` or `"Anthropic"`).

Agent-mode variations (`_ldMeta.mode` `agent`) are not served by this package yet: they fail with `NoHandlerException`.

## Examples

One chat client for every variation:

<!-- snippet: quick-start -->
```csharp
using System;
using System.Threading.Tasks;
using LaunchDarkly.AI.Server;
using LaunchDarkly.AI.Server.ExtensionsAI;
using LaunchDarkly.Sdk;
using Microsoft.Extensions.AI;

// chatClient is any Microsoft.Extensions.AI IChatClient (OpenAI, Azure OpenAI, Ollama, ...).
var config = LdAi.Config(new ConfigArgs
{
    Key = "my-ai-config",
    Handler = ChatClientHandler.Create(chatClient),
});

// The first invocation initializes the SDK from the LD_SDK_KEY environment variable.
var response = await config.InvokeAsync("What is a feature flag?", Context.New("user-123"));
Console.WriteLine(response.Response);
Console.WriteLine($"{response.Usage.Total} tokens, run {response.TrackData.RunId}");

// On application exit: flush events and close the LaunchDarkly client.
await LdAi.ShutdownAsync();
```

One chat client per provider:

<!-- snippet: multi-provider -->
```csharp
// One handler per provider. The variation's provider.name selects the handler,
// so changing the provider in LaunchDarkly changes the client that runs.
var config = LdAi.Config(new ConfigArgs
{
    Key = "my-ai-config",
    Handlers = new[]
    {
        ChatClientHandler.Create(openAiClient, new ChatClientHandlerOptions { Providers = new[] { "OpenAI" } }),
        ChatClientHandler.Create(anthropicClient, new ChatClientHandlerOptions { Providers = new[] { "Anthropic" } }),
    },
});

var response = await config.InvokeAsync("Summarize our rollout policy.", Context.New("user-123"));
```

A chat client chosen per request from the evaluated variation, so the model the variation names is the one called:

<!-- snippet: client-factory -->
```csharp
// Choose the chat client per request, from the evaluated variation's provider and model.
var handler = ChatClientHandler.Create((config, cancellationToken) =>
    new ValueTask<IChatClient>(chatClientFor(config.Provider.Name, config.Model.Name)));
```

Build the handler and invoke in one call:

<!-- snippet: chat-client-messages -->
```csharp
// Build the handler and invoke the config in one call.
var response = await ChatClientMessages.InvokeAsync(
    "my-ai-config",
    "What is a feature flag?",
    Context.New("user-123"),
    new ChatClientMessagesOptions { ChatClient = chatClient });
```

### Code-defined prompts

To get runtime control over a prompt you keep in code, pass your own `ChatOptions`, messages and `IChatClient` through `ChatClientResolver.ResolveChatOptionsAsync` (one call); without that call, prompts synced with `ldcli` get offline evaluations and visibility only. Your code's prompt is the default, and LaunchDarkly decides per request:

- **The linked variation** (`LinkedVariation`, the key `ldcli sync prompts link` prints) is served and code-owned: your own content runs, tracked under that variation. When LaunchDarkly's copy differs, the root span carries `launchdarkly.code.drift = true` and the SDK logs it once per variation version.
- **The linked variation is owned by LaunchDarkly** (`_ldMeta.managedInCode` is `false`, for example after `ldcli sync prompts detach`): LaunchDarkly's content is applied to a copy, as for another variation, with `Source` `variation`, and edits in LaunchDarkly reach production with no deploy. A missing or non-boolean `managedInCode` means code-owned. Ownership is read on every evaluation.
- **Another variation** is served (a duplicate, a guarded rollout's candidate, an experiment arm): a copy of your options gets its instructions, model id, parameters and tool selection. A variation that defines no prompt (no messages, and empty or missing instructions, as with classifiers only) keeps your prompt and still applies its model id, parameters and tools. Your objects are never changed.
- **The config is off, missing, unreachable or invalid**, or the variation is on another `Provider` than yours: your own objects come back, nothing is tracked, and the condition is logged once. There is no kill switch: check `LdAi.InspectConfigAsync` to stop the agent from LaunchDarkly.

Call the returned `ChatClient`: each call, with `GetResponseAsync` or `GetStreamingResponseAsync`, is one run, tracked like `InvokeAsync` (duration, success or error, tokens, one run ID, spans), and the wrapped tools report each call when the client runs a tool loop. A call is one `chat` span, even when a tool loop inside your client (`UseFunctionInvocation()`) makes several model turns: the `execute_tool` spans sit under the run's root, not beside one `chat` span per turn as with `ChatClientHandler`. A tool call is tracked under the tool's name when it is a tool key of the served variation; another tool gets its span but no tool-call event. A streamed call takes its tokens from the streamed usage, and its tool calls are tracked as in a blocking call; time to first token is not recorded yet. A call that throws or is cancelled ends the run at once as a failure, never a success, with the tokens it reported before it ended; its spans carry `error.type` (the exception's type name, or `cancelled` with `launchdarkly.run.cancelled = true`) and `http.response.status_code` when the exception has one. A stream you stop reading before its end is cancelled too, and its spans also carry `launchdarkly.stream.abandoned = true`. A tool that fails on its own gets `error.type` `tool_error`; a cancelled one gets `cancelled`.

<!-- snippet: resolve-chat-options -->
```csharp
// The app's own prompt, options and client, linked to an AI Config with ldcli.
var options = new ChatOptions { ModelId = "gpt-4o-mini", Instructions = "You answer questions about feature flags." };
var messages = new List<ChatMessage> { new ChatMessage(ChatRole.User, question) };

// One call: LaunchDarkly decides per request what runs, and the returned client tracks it.
var resolved = await ChatClientResolver.ResolveChatOptionsAsync(new ResolveChatOptionsArgs
{
    Key = "my-ai-config",
    Context = Context.New("user-123"),
    LinkedVariation = "code",
    ChatClient = chatClient,
    Options = options,
    Messages = messages,
});
var response = await resolved.ChatClient.GetResponseAsync(resolved.Messages!, resolved.Options);
```

The [examples](https://github.com/launchdarkly/dotnet-ai-sdk/tree/main/examples) run this handler against a scripted `IChatClient`, with no network access.

## Environment variables

The package reads none. The core package reads `LD_SDK_KEY` when it initializes itself. Model provider credentials belong to the `IChatClient` you build.

## API reference

All public types are in the `LaunchDarkly.AI.Server.ExtensionsAI` namespace.

| Member | Description |
|---|---|
| `ChatClientHandler.Create(IChatClient client[, ChatClientHandlerOptions options])` | A handler that sends every request to `client`. Returns a `ProviderHandler`. |
| `ChatClientHandler.Create(Func<AiConfig, CancellationToken, ValueTask<IChatClient>> clientFactory[, ChatClientHandlerOptions options])` | A handler that asks `clientFactory` for a chat client once per request, with the evaluated config. |
| `ChatClientMessages.InvokeAsync(string configKey, string? userInput, Context context, ChatClientMessagesOptions? options = null, CancellationToken cancellationToken = default)` | Builds a `ChatClientHandler` and invokes the config with it. Returns a `ProviderResponse`. |

**`ChatClientHandlerOptions`**: `CaptureContent` (`bool?`, overrides `LdAi.Configure` for this handler) and `Providers` (the provider names this handler serves; `null` serves any).

**`ChatClientMessagesOptions`**: `ChatClient` or `ChatClientFactory` (exactly one is required in this version), `Variables`, `History`, `ToolHandlers`, `Registry`, `CaptureContent` and `Providers`. With neither a client nor a factory, or with both, the call throws `ArgumentException` with `ParamName` `options`. A default client built from the config's provider is planned for a later version.

What a request sends:

- **Messages:** the variation's `messages`, with its system-role messages joined into one system message, or its `instructions` as the system message when it has no messages; then the `history` (text only; system-role turns are dropped); then the user input. `{{...}}` placeholders in the variation are rendered from the `variables` and the context (`{{ldContext.key}}`).
- **Options:** the model ID is the variation's `model.name` (with the cross-region inference prefix from `model.region` when `provider.name` is `Bedrock`). From `model.parameters`, by snake_case key: `temperature`, `max_tokens`, `top_p`, `top_k`, `frequency_penalty`, `presence_penalty`, `seed`, and `stop_sequences` or `stop`. Other keys are dropped. An `outputFormat` is sent as a JSON-schema response format.
- **Tools:** each tool the variation attaches that has a `FunctionTool` under the same key. The model sees the tool under that key, as in the other LaunchDarkly AI SDKs; the tool's `name` field is not used. The handler runs the model's tool calls in a loop on `FunctionInvokingChatClient`, one at a time, until the model answers without a tool call. A tool's exception ends the run and is rethrown, and its `execute_tool` span gets `error.type` `tool_error`, or `cancelled` with `launchdarkly.run.cancelled = true` when a cancellation ended it; a call to a tool that was not offered fails with `LdAiException`. A `NativeTool` is not offered (this handler has no built-in tools) and is skipped with one warning per tool key.

The response is the text of the last model turn, with the usage summed over every turn.

A request that throws or is cancelled ends the run at once as a failure, never a success. Every span the failure ends gets `error.type` (the exception's type name, or `cancelled` with `launchdarkly.run.cancelled = true` for an `OperationCanceledException`) and `http.response.status_code` when the exception has one, and the exception reaches the caller unchanged. The `invoke_agent` span keeps the usage of the turns that finished, and through `InvokeAsync` the run sends that usage as token events after its error and duration. Called directly, outside `InvokeAsync`, the handler labels its spans the same way and sends no events.

## Dependencies

| Package | Version | Why |
|---|---|---|
| `LaunchDarkly.AI.Server` | this repository | The core SDK. |
| `Microsoft.Extensions.AI.Abstractions` | 10.11.0 or later | `IChatClient` and the message, tool and usage types. |
| `Microsoft.Extensions.AI` | 10.11.0 or later | The tool loop (`FunctionInvokingChatClient`). |
| `System.Text.Json` | 10.0.16 or later, except on .NET 10.0 | Raises the 10.0.13 that `Microsoft.Extensions.AI` 10.11 brings in, which has known vulnerabilities. |

On .NET 8.0 and .NET Standard 2.0, this package needs `System.Text.Json` 10.0.16, and `Microsoft.Extensions.AI` 10.11.0 brings in `System.Diagnostics.DiagnosticSource` 10.0.13, among other 10.0.13 packages. Those are higher than the 8.x versions the core package needs on .NET Standard 2.0, so an application that references either package at an earlier version gets a package downgrade warning (NU1605, an error by default) and must raise that version. On .NET 10.0 both are part of the runtime.

## Migration notes

None yet: 0.1.0 is the first beta.

## Supported .NET versions

- .NET 8.0 and .NET 10.0
- .NET Standard 2.0, which includes .NET Framework 4.6.2 and later
