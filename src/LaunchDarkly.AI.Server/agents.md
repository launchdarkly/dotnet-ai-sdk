# LaunchDarkly.AI.Server: agents.md

The architectural contract of the core package, for contributors and coding agents. The repository-wide rules are in [`AGENTS.md`](../../AGENTS.md); the user-facing guide is [`README.md`](README.md).

## Role and tier

**Tier 0, the core client.** It evaluates AI Configs, selects a handler, scopes and tracks tools, tracks each invocation and owns the process-wide client. It is not a handler and has no `ProvidesFor` of its own. It never references a provider SDK or `Microsoft.Extensions.AI`; provider packages (Tier 1) reference it.

## File map

| File | Responsibility |
|---|---|
| `LdAi.cs` | The static entry point: initialization, shutdown, `Configure`, `Config`, `InspectConfigAsync`, `CreateHandler`, `ParseTemplate`, and the hidden provider-package hooks. |
| `ILdAiClient.cs` | The process-wide client as an interface, for injection and test doubles. |
| `InitOptions.cs` | SDK key, base URIs and start wait time for `InitClientAsync`. |
| `SdkOptions.cs` | Process-wide defaults set with `Configure` (content capture). |
| `Config.cs` | `ConfigArgs`, the bound `Config` and its `InvokeAsync` flow, and handler selection. |
| `ResolvePrompt.cs` | Code-defined prompts, the prompt form: `Prompt`, `ResolvePromptArgs`, `ResolvedPrompt` and its `TrackAsync`, `TrackedOutput`, `ResolvedSource`. |
| `Handlers.cs` | The handler contract: `ProvidesFor`, `HandlerRequest`, `HandlerResult`, `CreateHandlerOptions`, `ProviderHandler`. |
| `Registry.cs` | The caller-owned set of handlers and tools, with replacement by identity and `Compose`. |
| `Tools.cs` | `ToolHandler`, `FunctionTool`, `NativeTool`, and tool scoping and tracking wrappers. |
| `Model.cs` | The evaluated config and result records, and the mode and role constants. |
| `Exceptions.cs` | `LdAiException` and its subclasses. |
| `SdkInfo.cs` | The SDK's name, version and language as reported in telemetry. |
| `Internal/BedrockModelId.cs` | The Bedrock cross-region inference-profile prefix rule for model IDs. |
| `Internal/CodeDefined.cs` | What every code-defined resolve form shares: the one flag evaluation and the behavior table (`CodeResolver`, `CodeResolution`), the prompt-shape conversion and drift fingerprint (`PromptShape`), and one tracked run (`CodeRun`). |
| `Internal/ConfigParser.cs` | Validates a variation and reads it into `AiConfig` and `VariationMeta`. |
| `Internal/EnvironmentIdHook.cs` | The client hook that reads the environment ID during the SDK's own config evaluation. |
| `Internal/InternalEvents.cs` | The SDK's own telemetry events, sent on an anonymous internal context. |
| `Internal/InvokeTracking.cs` | The duration, success or error and token events of an invocation. |
| `Internal/IsExternalInit.cs` | Lets netstandard2.0 compile init-only setters and records. |
| `Internal/JudgeWarning.cs` | The once-per-config-key warning that judges do not run yet. |
| `Internal/LdAiClient.cs` | The `ILdAiClient` implementation that stands for the singleton. |
| `Internal/Lifecycle.cs` | The singleton, the shared initialization attempt, and teardown. |
| `Internal/Modes.cs` | Maps a variation's mode to the handler mode. |
| `Internal/OnceKeys.cs` | Once-per-process keys, for warnings logged once. |
| `Internal/SdkInfoReporter.cs` | Registered AI packages and their once-per-client package-information events. |
| `Internal/SdkLog.cs` | The SDK's logger: the LaunchDarkly client's when there is one. |
| `Internal/SdkState.cs` | The `Configure` defaults and the lock that fixes them after the first invocation. |
| `Internal/StructuredOutput.cs` | Parses a handler's output as JSON when the config sets an output format. |
| `Internal/TaskExtensions.cs` | Waits on a shared task with a caller's own cancellation token. |
| `Internal/Telemetry.cs` | The `LaunchDarkly.AI.Server` activity source and the span helpers every handler uses. |
| `Internal/RunFailure.cs` | How a failed or cancelled run labels the spans it ends (`error.type`, `launchdarkly.run.cancelled`, `http.response.status_code`), shared by handler and code-defined runs. |
| `Internal/SpentUsage.cs` | The sink a handler reports the usage it spent before a failure to. |
| `Internal/Template.cs` | Renders `{{name}}` and `{{a.b}}` placeholders. |
| `Internal/TestHooks.cs` | Test-only seams, reachable through `InternalsVisibleTo`. |
| `Internal/UsageParser.cs` | Normalizes a handler's raw token counts into `TokenUsage`. |
| `Internal/UsageReporter.cs` | Once-per-client helper-usage events, held until a client exists. |
| `Internal/Variables.cs` | Builds the variables a handler receives (`ldContext` and the tracking entries). |

## Public exports

The public types, all in `LaunchDarkly.AI.Server` (the exact members are in `PublicAPI.Unshipped.txt`; update this list with it):

```text
LdAi                 InitClientAsync, GetClient, ShutdownAsync, Configure, Config,
                     InspectConfigAsync, ResolvePromptAsync, CreateHandler, ParseTemplate,
                     RegisterAiSdkPackage, ReportUsage (hidden: for provider packages)
ILdAiClient          Config, InspectConfigAsync, ShutdownAsync, LdClient
InitOptions          SdkOptions
Config               ConfigArgs
ProviderHandler      ProvidesFor  HandlerModes  HandlerRequest  HandlerResult  CreateHandlerOptions
Registry
ToolHandler          FunctionTool  NativeTool
AiConfig             ModelConfig  ProviderConfig  ConfigMessage  ToolDefinition  VariationMeta
HistoryMessage       MessageRoles
ProviderResponse     TokenUsage  InputTokenDetails  TrackData  InspectResult
ResolvePromptArgs    Prompt  ResolvedPrompt  TrackedOutput  ResolvedSource
LdAiException        AiConfigNotFoundException  AiConfigDisabledException
                     NoHandlerException  ConfigureLockedException
```

## Implementation details

**Lifecycle invariants** (`Internal/Lifecycle.cs`):

- There is one process-wide client. Every change to it happens under one lock; the LaunchDarkly client is built and closed outside the lock.
- Concurrent first calls share one initialization attempt. A failed attempt is not cached, so the next call tries again. A caller's cancellation token cancels only its own wait. When every caller has cancelled by the time the client is built, the attempt closes that client instead of installing it; a call that joins before then still gets it.
- With an SDK key, the first successful initialization wins and later options are ignored. `InitClientAsync(ILdClient)` replaces an attempt in flight, but not an installed client: with one installed, it returns that client and neither installs nor closes the passed one (call `ShutdownAsync` first to switch). It does not check that the client has initialized.
- `ShutdownAsync` detaches the client at once, restores the `Configure` defaults, re-arms the once-per-client warnings and events, then flushes and disposes the LaunchDarkly client off the caller's thread. A second call does nothing.
- `Configure` is locked by the first invocation: the same options are accepted again, different ones throw `ConfigureLockedException`.

**`Config(...).InvokeAsync` flow** (`Config.cs`):

1. `LdAi.Config` copies the local handlers and tools. The registry is read again on each invocation.
2. Get the LaunchDarkly client, initializing from `LD_SDK_KEY` when there is none.
3. Evaluate the flag as JSON (`JsonVariation` with a `null` default), reading the environment ID the client hands its hooks for that evaluation (`Internal/EnvironmentIdHook.cs`, added to every client the SDK builds), and parse it: no value throws `AiConfigNotFoundException`, a variation not enabled throws `AiConfigDisabledException`, an invalid one throws `LdAiException`. A judge configuration logs the once-per-key warning.
4. Select the handler from the local handlers, then the registry's, by `provider.name` and the normalized mode.
5. Create the `TrackData` with a new run ID and the environment ID, when known. The environment ID is internal: the span helpers write it as `launchdarkly.environment.id` and `feature_flag.set.id`, and it is not sent with the events.
6. Scope the tools to the ones the variation attaches (local tools win over the registry's), and wrap each to track its call. A `NativeTool` becomes a tracking stub.
7. Build the handler's variables: the caller's, plus `ldContext`, the tracking entries the span helpers read, and a new spent-usage sink (`Internal/SpentUsage.cs`) under `__ldSpentUsage`, which replaces any caller value there.
8. Run the handler. Its exception, an `OperationCanceledException` included, is tracked as an error (`$ld:ai:duration:total` and `$ld:ai:generation:error` once each, never a success), then the token counts above zero for the usage the handler reported to the sink, and rethrown unchanged. Otherwise track the duration, success and normalized usage, and return the response, parsed as JSON when the variation sets `outputFormat`.

**Code-defined prompts** (`ResolvePrompt.cs`, `Internal/CodeDefined.cs`). The app keeps its prompt in code and runs its provider itself; the code's values are the default and LaunchDarkly decides per request. Every resolve form (this one, and `ChatClientResolver` in `LaunchDarkly.AI.Server.ExtensionsAI`) goes through `CodeResolver`:

1. Report the form's usage ID, then validate: an empty key or linked variation throws `ArgumentException`. Nothing else throws, apart from cancellation.
2. Get the LaunchDarkly client (lazy init) and evaluate once with `JsonVariationDetail`, through `EnvironmentIdHook.Evaluate` so each run's `TrackData` carries the environment ID, as `InvokeAsync`'s does. Unreachable (no client, not initialized, `CLIENT_NOT_READY`, or the client throws), missing, invalid and disabled each give the fallback: the code's own values, no events, no spans, logged once per process per config key (info for disabled, warning otherwise).
3. The served variation's key equals `LinkedVariation` (ordinal) and `VariationMeta.ManagedInCode` is not `false`: the linked row (code-owned). `ConfigParser` sets `ManagedInCode` only from a JSON boolean; absent and non-boolean values stay `null`, which is code-owned. When it is `false` (LaunchDarkly owns the linked variation, for example after a detach), the row is step 4's, under the linked variation's key and version, with one info line per variation version and no drift. It is read from each evaluation, never cached. The code's values come back unchanged and unrendered, tracked under that variation. When the code's prompt or model differs from the served copy (trailing whitespace trimmed), each run's root span has `launchdarkly.code.drift = true` and an info line is logged once per variation version.
4. Any other key, or the LaunchDarkly-owned linked variation: the variation's prompt (rendered with the variables and `ldContext`, converted to the code's shape), model, provider and parameters (merged key by key over the code's). A variation that defines no prompt (empty instructions, or neither instructions nor messages, as with classifiers only) keeps the code's prompt in every form (`PromptShape.HasPrompt`), and its model, parameters and, in the `IChatClient` form, tools still apply. A variation the `IChatClient` form cannot run (another provider, see its agents.md), or a failure in the SDK while mapping, gives the fallback with one warning (or error).
5. Each `TrackAsync` (or, in the `IChatClient` form, each call on the wrapped client) is one run (`CodeRun`): a new run ID, an `invoke_agent` root with the `feature_flag` event and a `chat` span, then duration, success or error, and token counts above zero, as `InvokeAsync` tracks them. In the prompt form `gen_ai.system` and `gen_ai.provider.name` are the same resolved provider name (the code's `Provider`, else the variation's), since no framework sits between the app and its provider, and token counts come only from the `describe` callback: without it a run tracks no tokens, logged once per config key at debug. A failure ends the run at once (`CodeRun.Fail`): `$ld:ai:duration:total` and `$ld:ai:generation:error` once each, then the token counts above zero for the usage spent before it ended, never a success, with that usage on the root. `RunFailure` labels each span the failure ends ERROR with `error.type` (the exception's type name, or `cancelled` for an `OperationCanceledException`, with `launchdarkly.run.cancelled = true`) and `http.response.status_code` when a `StatusCode` or `Status` property on the exception or an inner one holds it. A judge configuration logs the once-per-key warning; judges and shadows do not run yet, so `TrackAsync` takes no shadow history. Tracking never fails the run.

The handler contract a provider package implements: a `ProviderHandler` built with `LdAi.CreateHandler(ProvidesFor, Func<HandlerRequest, CancellationToken, Task<HandlerResult>>)`. The request's `Config`, `UserInput`, `ToolHandlers`, `Variables` and `History` are its four contract parameters plus history. Agent graphs (`graph()`) are not in .NET yet.

## OTel setup

The package writes spans on the `System.Diagnostics.ActivitySource` named `LaunchDarkly.AI.Server` (`Internal/Telemetry.cs`). In this version `InitClientAsync` registers no tracer provider and no exporter: the application does, and handler packages do neither. To export with OpenTelemetry:

```bash
dotnet add package OpenTelemetry.Extensions.Hosting
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol
```

Then add the source to the tracer provider (`.AddSource("LaunchDarkly.AI.Server")`) and set the endpoint with the exporter's options or `OTEL_EXPORTER_OTLP_ENDPOINT`. The SDK reads no OpenTelemetry environment variables and stamps no resource attributes. `StartActivity` returns `null` when nothing listens, so every span helper accepts a `null` activity.

## `InitClientAsync`: when to call it

Explicit initialization is optional. The three paths:

- **Lazy (default):** the first `InvokeAsync` or `InspectConfigAsync` initializes from `LD_SDK_KEY`. The first call pays the connection time (up to the 10-second start wait).
- **Options:** call `InitClientAsync(new InitOptions { ... })` at startup to pass the SDK key in code, set base URIs (non-production or Relay Proxy), change the start wait time, or warm the connection before the first request.
- **Bring your own client:** call `InitClientAsync(ILdClient)` when the application already builds its `LdClient` (custom data source or store, logging, or a test data source). The application owns that client's configuration and readiness. Such a client has no environment-ID hook, so its runs' spans carry no environment ID.

## Dependencies

| Package | Version | Targets | Why |
|---|---|---|---|
| `LaunchDarkly.ServerSdk` | `[8.17.2, 9.0.0)` | all | Flag evaluation, events and logging. |
| `System.Text.Json` | 8.0.6 or later | netstandard2.0 | Parsing variations and serializing span values. In-box on .NET 8 and later. |
| `System.Diagnostics.DiagnosticSource` | 8.0.1 or later | netstandard2.0 | `ActivitySource` for spans. In-box on .NET 8 and later. |
| `Microsoft.CodeAnalysis.PublicApiAnalyzers` | build only | all | Keeps `PublicAPI.*.txt` in step with the code. |
| `Microsoft.NETFramework.ReferenceAssemblies` | build only | net462 tests | Builds the .NET Framework tests on any OS. |

## Common pitfalls

1. **`ShutdownAsync` disposes a client you passed in.** After `InitClientAsync(ldClient)`, shutting down the AI SDK flushes and disposes that `LdClient` too. An application that keeps using the client for flags must shut the AI SDK down last.
2. **A tool key that differs from the variation's is dropped silently.** Tools are scoped by exact, case-sensitive key. A registered tool under another key is never offered, and the model answers without it; nothing is logged.
3. **`Configure` after the first invocation throws.** Call `LdAi.Configure` at startup. In tests, `ShutdownAsync` restores the defaults.
4. **No spans without a listener.** If the tracer provider does not add the `LaunchDarkly.AI.Server` source, no spans are created and nothing reports it. LaunchDarkly events are sent either way.
5. **Lazy initialization without `LD_SDK_KEY`.** `InvokeAsync` throws `LdAiException`, but `InspectConfigAsync` returns the error in `InspectResult.Error` and does not throw.
