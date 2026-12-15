using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using LaunchDarkly.AI.TestHelpers;
using LaunchDarkly.Logging;
using Microsoft.Extensions.AI;
using Xunit;

namespace LaunchDarkly.AI.Server.ExtensionsAI.Tests
{
    /// <summary>
    /// Code-defined prompts for <see cref="IChatClient"/> apps:
    /// <see cref="ChatClientResolver.ResolveChatOptionsAsync"/>, one test per row of the behavior table,
    /// plus the copy rules, tool selection, tracking through the wrapped client and tools, and content capture.
    /// </summary>
    public class ResolveChatOptionsTests : LdAiTestBase
    {
        private const string CodeText = "Be helpful.";

        private readonly FakeChatClient _chat = new FakeChatClient();

        private static AIFunction Lookup(List<string>? ran = null) =>
            AIFunctionFactory.Create((string q) => { ran?.Add(q); return "found " + q; }, "lookup", "The code's lookup.");

        private static AIFunction Other() => AIFunctionFactory.Create((string q) => q, "other", "Another code tool.");

        private static ChatOptions CodeOptions(params AITool[] tools) => new ChatOptions
        {
            ModelId = "code-model",
            Instructions = CodeText,
            Temperature = 0.1f,
            MaxOutputTokens = 99,
            Tools = tools.Length == 0 ? null : tools.ToList(),
            AdditionalProperties = new AdditionalPropertiesDictionary { ["x"] = 1 },
        };

        private ResolveChatOptionsArgs Args(
            ChatOptions? options = null,
            IReadOnlyList<ChatMessage>? messages = null,
            string linked = "v1",
            string? provider = null,
            bool? capture = null) => new ResolveChatOptionsArgs
            {
                Key = Fixtures.ConfigKey,
                Context = Fixtures.UserContext,
                LinkedVariation = linked,
                ChatClient = _chat,
                Options = options,
                Messages = messages,
                Provider = provider,
                CaptureContent = capture,
                Variables = new Dictionary<string, object?> { ["name"] = "Ada" },
            };

        private static FakeLdClient Serve(Action<JsonObject>? edit = null)
        {
            var fake = UseFakeClient();
            fake.Variations[Fixtures.ConfigKey] = Fixtures.EnabledConfig(edit: edit);
            return fake;
        }

        private static void Candidate(JsonObject j)
        {
            j["_ldMeta"]!["variationKey"] = "candidate";
            j["instructions"] = "Served for {{name}}.";
            j["model"] = new JsonObject
            {
                ["name"] = "served-model",
                ["parameters"] = new JsonObject { ["temperature"] = 0.9, ["top_p"] = 0.5 },
            };
        }

        private static IReadOnlyList<ChatMessage> UserMessages() => new List<ChatMessage> { new ChatMessage(ChatRole.User, "question") };

        private IReadOnlyList<string> Logged(LogLevel level) =>
            Logs.GetMessages().Where(m => m.Level == level).Select(m => m.Text).ToList();

        private static IReadOnlyList<TrackedEvent> AiEvents(FakeLdClient fake) =>
            fake.Tracks.Where(t => t.Name.StartsWith("$ld:ai:", StringComparison.Ordinal) && t.Name != "$ld:ai:sdk:usage" && t.Name != "$ld:ai:sdk:info").ToList();

        private static void AssertUnchanged(ChatOptions options, IList<AITool>? tools)
        {
            Assert.Equal("code-model", options.ModelId);
            Assert.Equal(CodeText, options.Instructions);
            Assert.Equal(0.1f, options.Temperature);
            Assert.Equal(99, options.MaxOutputTokens);
            Assert.Null(options.TopP);
            Assert.Same(tools, options.Tools);
            if (tools != null)
            {
                Assert.All(tools, t => Assert.IsNotType<DelegatingAIFunction>(t, exactMatch: false));
            }
        }

        // ---- The linked variation ----

        [Fact]
        public async Task LinkedVariation_ReturnsACopyWithTheCodesContent_AndTracksEachCall()
        {
            var fake = Serve(j => j["model"] = new JsonObject { ["name"] = "code-model" });
            var options = CodeOptions(Lookup());
            var tools = options.Tools;
            var messages = UserMessages();
            using var spans = new SpanRecorder();
            _chat.ThenText("answer", FakeChatClient.Usage(3, 4));

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(options, messages));
            var response = await resolved.ChatClient.GetResponseAsync(resolved.Messages!, resolved.Options);

            Assert.Equal(ResolvedSource.Linked, resolved.Source);
            Assert.Equal("v1", resolved.VariationKey);
            Assert.NotSame(options, resolved.Options);
            Assert.Equal("code-model", resolved.Options!.ModelId);
            Assert.Equal(CodeText, resolved.Options.Instructions);
            Assert.Equal(0.1f, resolved.Options.Temperature);
            Assert.Equal(1, resolved.Options.AdditionalProperties!["x"]);
            Assert.Equal("lookup", Assert.Single(resolved.Options.Tools!).Name);
            Assert.Same(messages, resolved.Messages);
            Assert.NotSame(_chat, resolved.ChatClient);
            AssertUnchanged(options, tools);

            Assert.Equal("answer", response.Text);
            Assert.Equal("v1", Assert.Single(fake.Events("$ld:ai:generation:success")).DataString("variationKey"));
            Assert.Equal(7.0, Assert.Single(fake.Events("$ld:ai:tokens:total")).Metric);
            Assert.Equal(spans.Root.SpanId, spans.Single("chat code-model").ParentSpanId);
            Assert.Null(spans.Root.Attr("launchdarkly.code.drift"));
        }

        [Fact]
        public async Task LinkedVariation_WithDifferentServedContent_KeepsTheCodeAndMarksDrift()
        {
            Serve(j => j["instructions"] = "Older prompt.");
            using var spans = new SpanRecorder();

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions()));
            await resolved.ChatClient.GetResponseAsync("hi", resolved.Options);
            await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions()));

            Assert.Equal(CodeText, resolved.Options!.Instructions);
            Assert.Equal("code-model", resolved.Options.ModelId);
            Assert.Equal(true, spans.Root.Attr("launchdarkly.code.drift"));
            Assert.Single(Logged(LogLevel.Info), m => m.Contains("differs from variation"));
        }

        [Fact]
        public async Task LinkedVariation_ComparesTheCodesSystemMessagesWhenItSetsNoInstructions()
        {
            Serve();
            using var spans = new SpanRecorder();
            var messages = new List<ChatMessage> { new ChatMessage(ChatRole.System, CodeText), new ChatMessage(ChatRole.User, "q") };

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(messages: messages));
            await resolved.ChatClient.GetResponseAsync(resolved.Messages!, resolved.Options);

            Assert.Null(spans.Root.Attr("launchdarkly.code.drift"));
        }

        // ---- Who owns the linked variation (_ldMeta.managedInCode) ----

        [Fact]
        public async Task LinkedVariationOwnedByLaunchDarkly_AppliesItsContentToACopy_TrackedUnderIt()
        {
            var fake = Serve(j =>
            {
                Candidate(j);
                j["_ldMeta"]!["variationKey"] = "v1";
                j["_ldMeta"]!["managedInCode"] = false;
            });
            var options = CodeOptions();
            using var spans = new SpanRecorder();

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(options));
            await resolved.ChatClient.GetResponseAsync("hi", resolved.Options);

            Assert.Equal(ResolvedSource.Variation, resolved.Source);
            Assert.Equal("v1", resolved.VariationKey);
            Assert.Equal("Served for Ada.", resolved.Options!.Instructions);
            Assert.Equal("served-model", resolved.Options.ModelId);
            AssertUnchanged(options, null);
            Assert.Equal("v1", Assert.Single(fake.Events("$ld:ai:generation:success")).DataString("variationKey"));
            Assert.Null(spans.Root.Attr("launchdarkly.code.drift"));
            Assert.Single(Logged(LogLevel.Info), m => m.Contains("owned by LaunchDarkly"));
        }

        [Fact]
        public async Task LinkedVariationOwnedByLaunchDarkly_OnAnotherProvider_FallsBackUntrackedWithTheWarning()
        {
            var fake = Serve(j =>
            {
                Candidate(j);
                j["_ldMeta"]!["variationKey"] = "v1";
                j["_ldMeta"]!["managedInCode"] = false;
            });
            var options = CodeOptions();

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(options, provider: "Anthropic"));
            await resolved.ChatClient.GetResponseAsync("hi", resolved.Options);

            Assert.Equal(ResolvedSource.Fallback, resolved.Source);
            Assert.Same(options, resolved.Options);
            Assert.Same(_chat, resolved.ChatClient);
            Assert.Empty(AiEvents(fake));
            Assert.Single(Logged(LogLevel.Warn), m => m.Contains("cannot run"));
        }

        [Theory]
        [InlineData("true")]
        [InlineData("absent")]
        [InlineData("\"false\"")]
        [InlineData("0")]
        [InlineData("null")]
        public async Task LinkedVariation_IsCodeOwnedUnlessManagedInCodeIsFalse(string value)
        {
            Serve(j =>
            {
                Candidate(j);
                j["_ldMeta"]!["variationKey"] = "v1";
                if (value != "absent")
                {
                    j["_ldMeta"]!["managedInCode"] = JsonNode.Parse(value);
                }
            });
            var options = CodeOptions();

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(options));

            Assert.Equal(ResolvedSource.Linked, resolved.Source);
            Assert.Equal(CodeText, resolved.Options!.Instructions);
            Assert.Equal("code-model", resolved.Options.ModelId);
        }

        // ---- Another variation ----

        [Fact]
        public async Task AnotherVariation_AppliesItsInstructionsModelAndParametersToACopy()
        {
            var fake = Serve(Candidate);
            var options = CodeOptions();
            var messages = UserMessages();

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(options, messages));
            await resolved.ChatClient.GetResponseAsync(resolved.Messages!, resolved.Options);

            Assert.Equal(ResolvedSource.Variation, resolved.Source);
            Assert.Equal("candidate", resolved.VariationKey);
            Assert.Equal("Served for Ada.", resolved.Options!.Instructions);
            Assert.Equal("served-model", resolved.Options.ModelId);
            Assert.Equal(0.9f, resolved.Options.Temperature);
            Assert.Equal(0.5f, resolved.Options.TopP);
            Assert.Equal(99, resolved.Options.MaxOutputTokens);
            Assert.Equal(1, resolved.Options.AdditionalProperties!["x"]);
            Assert.Same(messages, resolved.Messages);
            AssertUnchanged(options, null);

            Assert.Equal("Served for Ada.", _chat.LastRequest.Options!.Instructions);
            Assert.Equal("served-model", _chat.LastRequest.Options.ModelId);
            Assert.Equal("candidate", Assert.Single(fake.Events("$ld:ai:generation:success")).DataString("variationKey"));
        }

        [Theory]
        [InlineData("classifiers-only")]
        [InlineData("empty-instructions")]
        public async Task AnotherVariationWithNoPrompt_KeepsTheCodesPrompt_AndAppliesItsModelAndTools(string shape)
        {
            var fake = Serve(j =>
            {
                Candidate(j);
                j["tools"] = new JsonObject { ["lookup"] = Fixtures.ToolJson("lookup") };
                if (shape == "classifiers-only")
                {
                    j.Remove("instructions");
                    j["classifiers"] = new JsonArray { new JsonObject { ["name"] = "c" } };
                }
                else
                {
                    j["instructions"] = "";
                }
            });
            var options = CodeOptions(Lookup(), Other());
            var systemMessages = new List<ChatMessage>
            {
                new ChatMessage(ChatRole.User, "first"),
                new ChatMessage(ChatRole.System, CodeText),
                new ChatMessage(ChatRole.User, "second"),
            };
            var noInstructions = CodeOptions();
            noInstructions.Instructions = null;

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(options, UserMessages()));
            var fromMessages = await ChatClientResolver.ResolveChatOptionsAsync(Args(noInstructions, systemMessages));
            await resolved.ChatClient.GetResponseAsync(resolved.Messages!, resolved.Options);

            Assert.Equal(ResolvedSource.Variation, resolved.Source);
            Assert.Equal("candidate", resolved.VariationKey);
            Assert.Equal(CodeText, resolved.Options!.Instructions);
            Assert.Equal("served-model", resolved.Options.ModelId);
            Assert.Equal(0.9f, resolved.Options.Temperature);
            Assert.Equal(new[] { "lookup" }, resolved.Options.Tools!.Select(t => t.Name).ToArray());
            Assert.Same(systemMessages, fromMessages.Messages);
            Assert.Null(fromMessages.Options!.Instructions);
            Assert.Equal("served-model", fromMessages.Options.ModelId);
            Assert.Equal(CodeText, _chat.LastRequest.Options!.Instructions);
            Assert.Equal("candidate", Assert.Single(fake.Events("$ld:ai:generation:success")).DataString("variationKey"));
            Assert.DoesNotContain(Logged(LogLevel.Warn), m => m.Contains("cannot run"));
        }

        [Fact]
        public async Task AnotherVariationWithEmptyInstructionsButMessages_RunsItsMessages()
        {
            Serve(j =>
            {
                Candidate(j);
                j["instructions"] = "";
                j["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = "Served for {{name}}." },
                };
            });

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions(), UserMessages()));
            await resolved.ChatClient.GetResponseAsync(resolved.Messages!, resolved.Options);

            Assert.Equal(ResolvedSource.Variation, resolved.Source);
            Assert.Equal("Served for Ada.", resolved.Options!.Instructions);
            Assert.Equal("served-model", resolved.Options.ModelId);
            Assert.Equal("Served for Ada.", _chat.LastRequest.Options!.Instructions);
        }

        [Fact]
        public async Task AnotherVariation_ReplacesTheCodesSystemMessagesInACopyOfTheList()
        {
            Serve(Candidate);
            var system = new ChatMessage(ChatRole.System, CodeText);
            var user = new ChatMessage(ChatRole.User, "q");
            var messages = new List<ChatMessage> { system, user };

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(messages: messages));

            Assert.NotSame(messages, resolved.Messages);
            Assert.Equal(2, resolved.Messages!.Count);
            Assert.Equal(ChatRole.System, resolved.Messages[0].Role);
            Assert.Equal("Served for Ada.", resolved.Messages[0].Text);
            Assert.Same(user, resolved.Messages[1]);
            Assert.Null(resolved.Options!.Instructions);
            Assert.Equal(new[] { system, user }, messages);
            Assert.Equal(CodeText, system.Text);
        }

        [Fact]
        public async Task AnotherVariation_PutsItsTextInTheFirstSystemMessagesPlace_AndKeepsTheOrder()
        {
            Serve(Candidate);
            var first = new ChatMessage(ChatRole.User, "first");
            var system = new ChatMessage(ChatRole.System, CodeText);
            var middle = new ChatMessage(ChatRole.Assistant, "middle");
            var later = new ChatMessage(ChatRole.System, "A later system message.");
            var last = new ChatMessage(ChatRole.User, "last");
            var messages = new List<ChatMessage> { first, system, middle, later, last };

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(messages: messages));

            Assert.Equal(4, resolved.Messages!.Count);
            Assert.Same(first, resolved.Messages[0]);
            Assert.Equal(ChatRole.System, resolved.Messages[1].Role);
            Assert.Equal("Served for Ada.", resolved.Messages[1].Text);
            Assert.Same(middle, resolved.Messages[2]);
            Assert.Same(last, resolved.Messages[3]);
            Assert.Equal(new[] { first, system, middle, later, last }, messages);
        }

        [Fact]
        public async Task AnotherVariation_WithTools_SelectsTheCodesToolsByNameAndReplacesDescriptions()
        {
            Serve(j =>
            {
                Candidate(j);
                j["tools"] = new JsonObject
                {
                    ["lookup"] = Fixtures.ToolJson("lookup", "Served description."),
                    ["missing"] = Fixtures.ToolJson("missing"),
                };
            });
            var hosted = new HostedWebSearchTool();
            var options = CodeOptions(Lookup(), Other(), hosted);
            var tools = options.Tools;

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(options));
            await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions(Lookup(), Other())));

            var names = resolved.Options!.Tools!.Select(t => t.Name).ToList();
            Assert.Equal(new[] { "lookup", hosted.Name }, names);
            Assert.Equal("Served description.", resolved.Options.Tools![0].Description);
            Assert.Same(hosted, resolved.Options.Tools[1]);
            Assert.Equal(3, tools!.Count);
            Assert.Equal("The code's lookup.", tools[0].Description);
            Assert.Single(Logged(LogLevel.Warn), m => m.Contains("\"missing\""));
        }

        [Fact]
        public async Task AnotherVariationWithoutTools_LeavesTheCodesToolsAsTheyAre()
        {
            Serve(Candidate);

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions(Lookup(), Other())));

            Assert.Equal(new[] { "lookup", "other" }, resolved.Options!.Tools!.Select(t => t.Name));
            Assert.Equal("The code's lookup.", resolved.Options.Tools![0].Description);
        }

        [Fact]
        public async Task AnotherVariationOnAnotherProvider_CannotRun_ReturnsTheAppsObjectsAndWarnsOnce()
        {
            var fake = Serve(Candidate);
            var options = CodeOptions();
            var messages = UserMessages();

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(options, messages, provider: "Anthropic"));
            await ChatClientResolver.ResolveChatOptionsAsync(Args(options, messages, provider: "Anthropic"));
            await resolved.ChatClient.GetResponseAsync(resolved.Messages!, resolved.Options);

            Assert.Equal(ResolvedSource.Fallback, resolved.Source);
            Assert.Same(options, resolved.Options);
            Assert.Same(messages, resolved.Messages);
            Assert.Same(_chat, resolved.ChatClient);
            Assert.Empty(AiEvents(fake));
            Assert.Single(Logged(LogLevel.Warn), m => m.Contains("\"candidate\"") && m.Contains("cannot run"));
        }

        [Fact]
        public async Task TheSameProviderInAnotherSpelling_CanRun()
        {
            Serve(Candidate);

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions(), provider: "openai"));

            Assert.Equal(ResolvedSource.Variation, resolved.Source);
        }

        // ---- Fallback rows ----

        public static TheoryData<string, LogLevel> FallbackRows() => new TheoryData<string, LogLevel>
        {
            { "disabled", LogLevel.Info },
            { "missing", LogLevel.Warn },
            { "invalid", LogLevel.Warn },
            { "unreachable", LogLevel.Warn },
            { "client-throws", LogLevel.Warn },
        };

        [Theory]
        [MemberData(nameof(FallbackRows))]
        public async Task FallbackRow_ReturnsTheAppsOwnObjects_TracksNothing_AndLogsOnce(string row, LogLevel level)
        {
            FakeLdClient? fake = row switch
            {
                "disabled" => Serve(j => j["_ldMeta"]!["enabled"] = false),
                "missing" => UseFakeClient(),
                "invalid" => Serve(j => j.Remove("provider")),
                "unreachable" => null,
                _ => Serve(),
            };
            if (row == "client-throws")
            {
                fake!.VariationException = new InvalidOperationException("boom");
            }

            var options = CodeOptions(Lookup());
            var tools = options.Tools;
            var messages = UserMessages();
            using var spans = new SpanRecorder();

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(options, messages));
            await ChatClientResolver.ResolveChatOptionsAsync(Args(options, messages));
            await resolved.ChatClient.GetResponseAsync(resolved.Messages!, resolved.Options);

            Assert.Equal(ResolvedSource.Fallback, resolved.Source);
            Assert.Null(resolved.VariationKey);
            Assert.Same(options, resolved.Options);
            Assert.Same(messages, resolved.Messages);
            Assert.Same(_chat, resolved.ChatClient);
            AssertUnchanged(options, tools);
            if (fake != null)
            {
                Assert.Empty(AiEvents(fake));
            }

            Assert.Empty(spans.Finished);
            Assert.Single(Logged(level), m => m.Contains(Fixtures.ConfigKey));
        }

        [Fact]
        public async Task ProgrammingErrorsThrow()
        {
            Serve();
            await Assert.ThrowsAsync<ArgumentException>(() => ChatClientResolver.ResolveChatOptionsAsync(Args(linked: "")));
            await Assert.ThrowsAsync<ArgumentException>(() => ChatClientResolver.ResolveChatOptionsAsync(new ResolveChatOptionsArgs
            {
                Key = Fixtures.ConfigKey,
                Context = Fixtures.UserContext,
                LinkedVariation = "v1",
            }));
            await Assert.ThrowsAsync<ArgumentNullException>(() => ChatClientResolver.ResolveChatOptionsAsync(null!));
        }

        // ---- Tracking ----

        [Fact]
        public async Task AToolLoopInTheAppsClient_IsOneRunWithItsToolCalls()
        {
            var fake = Serve(j =>
            {
                j["tools"] = new JsonObject { ["lookup"] = Fixtures.ToolJson("lookup") };
                j["model"] = new JsonObject { ["name"] = "code-model" };
            });
            var ran = new List<string>();
            _chat.ThenToolCall("lookup", new Dictionary<string, object?> { ["q"] = "flags" }, "call-1").ThenText("done", FakeChatClient.Usage(5, 6));
            var app = new ChatClientBuilder(_chat).UseFunctionInvocation().Build();
            using var spans = new SpanRecorder();

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(new ResolveChatOptionsArgs
            {
                Key = Fixtures.ConfigKey,
                Context = Fixtures.UserContext,
                LinkedVariation = "v1",
                ChatClient = app,
                Options = CodeOptions(Lookup(ran)),
            });
            var response = await resolved.ChatClient.GetResponseAsync("look it up", resolved.Options);

            Assert.Equal("done", response.Text);
            Assert.Equal(new[] { "flags" }, ran);
            var root = spans.Root;
            var tool = spans.Single("execute_tool lookup");
            Assert.Equal(root.SpanId, tool.ParentSpanId);
            Assert.Equal("call-1", tool.AttrString("gen_ai.tool.call.id"));
            Assert.Equal("found flags", tool.AttrString("gen_ai.tool.call.result"));
            var call = Assert.Single(fake.Events("$ld:ai:tool_call"));
            Assert.Equal("lookup", call.DataString("toolKey"));
            var runIds = AiEvents(fake).Select(e => e.DataString("runId")).Distinct().ToList();
            Assert.Equal(root.AttrString("launchdarkly.run.id"), Assert.Single(runIds));
            Assert.Single(fake.Events("$ld:ai:generation:success"));
            Assert.Empty(spans.Open);
        }

        [Fact]
        public async Task ATrackedToolCalledOutsideARun_OnlyCallsTheTool()
        {
            var fake = Serve();
            var ran = new List<string>();
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions(Lookup(ran))));

            var function = (AIFunction)resolved.Options!.Tools![0];
            await function.InvokeAsync(new AIFunctionArguments { ["q"] = "x" });

            Assert.Equal(new[] { "x" }, ran);
            Assert.Empty(fake.Events("$ld:ai:tool_call"));
        }

        private async Task<ResolvedChatOptions> ResolveWithToolLoopAsync(ChatOptions options, string linked = "v1")
        {
            var app = new ChatClientBuilder(_chat).UseFunctionInvocation().Build();
            return await ChatClientResolver.ResolveChatOptionsAsync(new ResolveChatOptionsArgs
            {
                Key = Fixtures.ConfigKey,
                Context = Fixtures.UserContext,
                LinkedVariation = linked,
                ChatClient = app,
                Options = options,
            });
        }

        [Fact]
        public async Task LinkedVariation_AToolTheVariationDoesNotAttach_GetsItsSpanButNoToolCallEvent()
        {
            var fake = Serve(j => j["tools"] = new JsonObject { ["lookup"] = Fixtures.ToolJson("lookup") });
            _chat.ThenToolCall("lookup", new Dictionary<string, object?> { ["q"] = "a" }, "c1")
                .ThenToolCall("other", new Dictionary<string, object?> { ["q"] = "b" }, "c2")
                .ThenText("done");
            using var spans = new SpanRecorder();
            var resolved = await ResolveWithToolLoopAsync(CodeOptions(Lookup(), Other()));

            await resolved.ChatClient.GetResponseAsync("go", resolved.Options);

            Assert.Equal("lookup", Assert.Single(fake.Events("$ld:ai:tool_call")).DataString("toolKey"));
            Assert.Equal(spans.Root.SpanId, spans.Single("execute_tool lookup").ParentSpanId);
            Assert.Equal(spans.Root.SpanId, spans.Single("execute_tool other").ParentSpanId);
        }

        [Fact]
        public async Task LinkedVariationWithoutTools_TracksNoToolCallEvents()
        {
            var fake = Serve();
            _chat.ThenToolCall("lookup", new Dictionary<string, object?> { ["q"] = "a" }).ThenText("done");
            using var spans = new SpanRecorder();
            var resolved = await ResolveWithToolLoopAsync(CodeOptions(Lookup()));

            await resolved.ChatClient.GetResponseAsync("go", resolved.Options);

            Assert.Empty(fake.Events("$ld:ai:tool_call"));
            Assert.NotNull(spans.Single("execute_tool lookup"));
        }

        [Theory]
        [InlineData("v1")]
        [InlineData("other-linked")]
        public async Task AToolWhoseNameDiffersFromItsKey_IsMatchedAndTrackedByTheKey(string linked)
        {
            // The variation's tool is keyed "lookup" with the name field "Lookup Weather". The code
            // function named by the key is selected and tracked under it; one named by the name field is not.
            var fake = Serve(j =>
            {
                j["tools"] = new JsonObject { ["lookup"] = Fixtures.ToolJson("Lookup Weather", "Served description.") };
            });
            var byName = AIFunctionFactory.Create((string q) => q, "Lookup Weather", "Named like the name field.");
            _chat.ThenToolCall("lookup", new Dictionary<string, object?> { ["q"] = "a" }, "c1")
                .ThenToolCall("Lookup Weather", new Dictionary<string, object?> { ["q"] = "b" }, "c2")
                .ThenText("done");
            var resolved = await ResolveWithToolLoopAsync(CodeOptions(Lookup(), byName), linked);

            await resolved.ChatClient.GetResponseAsync("go", resolved.Options);

            Assert.Equal("lookup", Assert.Single(fake.Events("$ld:ai:tool_call")).DataString("toolKey"));
            if (linked == "other-linked")
            {
                Assert.Equal(ResolvedSource.Variation, resolved.Source);
                var offered = Assert.Single(resolved.Options!.Tools!);
                Assert.Equal("lookup", offered.Name);
                Assert.Equal("Served description.", offered.Description);
            }
        }

        [Fact]
        public async Task AFailedTool_MarksItsSpanWithTheToolErrorType()
        {
            Serve(j => j["tools"] = new JsonObject { ["lookup"] = Fixtures.ToolJson("lookup") });
            var failing = AIFunctionFactory.Create(string (string q) => throw new InvalidOperationException("lookup failed"), "lookup");
            _chat.ThenToolCall("lookup", new Dictionary<string, object?> { ["q"] = "a" }).ThenText("done");
            using var spans = new SpanRecorder();
            var resolved = await ResolveWithToolLoopAsync(CodeOptions(failing));

            await resolved.ChatClient.GetResponseAsync("go", resolved.Options);

            var span = spans.Single("execute_tool lookup");
            Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, span.Status);
            Assert.Equal("tool_error", span.AttrString("error.type"));
            Assert.Equal(typeof(InvalidOperationException).FullName, span.Event("exception")!.Value.EventAttr("exception.type"));
            Assert.Null(spans.Root.Attr("error.type"));
        }

        [Fact]
        public async Task ACancelledTool_IsMarkedCancelled_NotToolError()
        {
            Serve(j => j["tools"] = new JsonObject { ["lookup"] = Fixtures.ToolJson("lookup") });
            var cancelled = AIFunctionFactory.Create(string (string q) => throw new OperationCanceledException("cancelled"), "lookup");
            _chat.ThenToolCall("lookup", new Dictionary<string, object?> { ["q"] = "a" }).ThenText("done");
            using var spans = new SpanRecorder();
            var resolved = await ResolveWithToolLoopAsync(CodeOptions(cancelled));

            try
            {
                await resolved.ChatClient.GetResponseAsync("go", resolved.Options);
            }
            catch (OperationCanceledException)
            {
                // Whether the client's tool loop rethrows a cancellation is its own choice.
            }

            var span = spans.Single("execute_tool lookup");
            Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, span.Status);
            Assert.Equal(typeof(OperationCanceledException).FullName, span.Event("exception")!.Value.EventAttr("exception.type"));
            Assert.Equal("cancelled", span.AttrString("error.type"));
            Assert.Equal(true, span.Attr("launchdarkly.run.cancelled"));
        }

        [Fact]
        public async Task ACancelledCall_IsAFailedRun_MarkedCancelledOnEverySpanItEnds()
        {
            var fake = Serve(j => j["tools"] = new JsonObject { ["lookup"] = Fixtures.ToolJson("lookup") });
            using var cancel = new System.Threading.CancellationTokenSource();
            var tool = AIFunctionFactory.Create(
                string (string q) =>
                {
                    cancel.Cancel();
                    cancel.Token.ThrowIfCancellationRequested();
                    return q;
                },
                "lookup");
            _chat.ThenToolCall("lookup", new Dictionary<string, object?> { ["q"] = "a" }).ThenText("done");
            using var spans = new SpanRecorder();
            var resolved = await ResolveWithToolLoopAsync(CodeOptions(tool));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolved.ChatClient.GetResponseAsync("go", resolved.Options, cancel.Token));

            Assert.Single(fake.Events("$ld:ai:generation:error"));
            Assert.Single(fake.Events("$ld:ai:duration:total"));
            Assert.Empty(fake.Events("$ld:ai:generation:success"));
            foreach (var span in new[] { spans.Root, Assert.Single(spans.Named("chat ")), spans.Single("execute_tool lookup") })
            {
                Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, span.Status);
                Assert.Equal("cancelled", span.AttrString("error.type"));
                Assert.Equal(true, span.Attr("launchdarkly.run.cancelled"));
            }

            Assert.Empty(spans.Open);
        }

        [Fact]
        public async Task TwoCallsOnTheWrappedClient_AreTwoRuns_AndConcurrentCallsDoNotMix()
        {
            var fake = Serve();
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions()));

            await Task.WhenAll(
                resolved.ChatClient.GetResponseAsync("a", resolved.Options),
                resolved.ChatClient.GetResponseAsync("b", resolved.Options));
            await resolved.ChatClient.GetResponseAsync("c", resolved.Options);

            var runIds = fake.Events("$ld:ai:generation:success").Select(e => e.DataString("runId")).ToList();
            Assert.Equal(3, runIds.Distinct().Count());
            Assert.All(runIds, id => Assert.Single(fake.Events("$ld:ai:duration:total"), d => d.DataString("runId") == id));
        }

        [Fact]
        public async Task AFailedCall_TracksAnErrorAndRethrows()
        {
            var fake = Serve();
            _chat.ThenThrow(new TimeoutException("slow"));
            using var spans = new SpanRecorder();
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions()));

            await Assert.ThrowsAsync<TimeoutException>(() => resolved.ChatClient.GetResponseAsync("hi", resolved.Options));

            Assert.Single(fake.Events("$ld:ai:generation:error"));
            Assert.Empty(fake.Events("$ld:ai:generation:success"));
            Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, spans.Root.Status);
            Assert.Empty(spans.Open);
        }

        [Fact]
        public async Task AStreamingCall_IsOneTrackedRun_WithTheStreamedUsage()
        {
            var fake = Serve();
            _chat.ThenText("streamed", FakeChatClient.Usage(2, 3));
            using var spans = new SpanRecorder();
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions()));

            var text = "";
            await foreach (var update in resolved.ChatClient.GetStreamingResponseAsync("hi", resolved.Options))
            {
                text += update.Text;
            }

            Assert.Equal("streamed", text);
            var success = Assert.Single(fake.Events("$ld:ai:generation:success"));
            Assert.Equal("v1", success.DataString("variationKey"));
            Assert.Single(fake.Events("$ld:ai:duration:total"));
            Assert.Equal(5.0, Assert.Single(fake.Events("$ld:ai:tokens:total")).Metric);
            Assert.Equal(2.0, Assert.Single(fake.Events("$ld:ai:tokens:input")).Metric);
            Assert.Equal(3.0, Assert.Single(fake.Events("$ld:ai:tokens:output")).Metric);
            var chat = spans.Single("chat code-model");
            Assert.Equal(spans.Root.SpanId, chat.ParentSpanId);
            Assert.Equal(2L, chat.Attr("gen_ai.usage.input_tokens"));
            Assert.Equal(3L, spans.Root.Attr("gen_ai.usage.output_tokens"));
            var runIds = AiEvents(fake).Select(e => e.DataString("runId")).Distinct().ToList();
            Assert.Equal(spans.Root.AttrString("launchdarkly.run.id"), Assert.Single(runIds));
            Assert.Empty(spans.Open);
        }

        [Fact]
        public async Task AStreamingToolLoop_TracksItsToolCallsAcrossYield_AndLeavesNoRunBehind()
        {
            var fake = Serve(j =>
            {
                j["tools"] = new JsonObject { ["lookup"] = Fixtures.ToolJson("lookup") };
                j["model"] = new JsonObject { ["name"] = "code-model" };
            });
            var ran = new List<string>();
            _chat.ThenToolCall("lookup", new Dictionary<string, object?> { ["q"] = "flags" }, "call-1").ThenText("done", FakeChatClient.Usage(5, 6));
            var app = new ChatClientBuilder(_chat).UseFunctionInvocation().Build();
            using var spans = new SpanRecorder();
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(new ResolveChatOptionsArgs
            {
                Key = Fixtures.ConfigKey,
                Context = Fixtures.UserContext,
                LinkedVariation = "v1",
                ChatClient = app,
                Options = CodeOptions(Lookup(ran)),
            });

            var text = "";
            await foreach (var update in resolved.ChatClient.GetStreamingResponseAsync("look it up", resolved.Options))
            {
                // The caller's flow never sees the run between updates.
                Assert.Null(Internal.TrackedChatClient.Current);
                text += update.Text;
            }

            Assert.Equal("done", text);
            Assert.Equal(new[] { "flags" }, ran);
            var root = spans.Root;
            var tool = spans.Single("execute_tool lookup");
            Assert.Equal(root.SpanId, tool.ParentSpanId);
            Assert.Equal("call-1", tool.AttrString("gen_ai.tool.call.id"));
            Assert.Equal("found flags", tool.AttrString("gen_ai.tool.call.result"));
            Assert.Equal("lookup", Assert.Single(fake.Events("$ld:ai:tool_call")).DataString("toolKey"));
            Assert.Single(fake.Events("$ld:ai:generation:success"));
            // Both streamed turns: the tool call (1 + 1) and the answer (5 + 6).
            Assert.Equal(13.0, Assert.Single(fake.Events("$ld:ai:tokens:total")).Metric);
            var runIds = AiEvents(fake).Select(e => e.DataString("runId")).Distinct().ToList();
            Assert.Equal(root.AttrString("launchdarkly.run.id"), Assert.Single(runIds));
            Assert.Empty(spans.Open);

            // After the stream, the tool is outside any run again.
            await ((AIFunction)resolved.Options!.Tools![0]).InvokeAsync(new AIFunctionArguments { ["q"] = "after" });
            Assert.Single(fake.Events("$ld:ai:tool_call"));
        }

        [Fact]
        public async Task AStreamThatFails_TracksAnErrorAndRethrows()
        {
            var fake = Serve();
            _chat.ThenThrow(new TimeoutException("slow"));
            using var spans = new SpanRecorder();
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions()));

            await Assert.ThrowsAsync<TimeoutException>(async () =>
            {
                await foreach (var update in resolved.ChatClient.GetStreamingResponseAsync("hi", resolved.Options))
                {
                }
            });

            Assert.Single(fake.Events("$ld:ai:generation:error"));
            Assert.Empty(fake.Events("$ld:ai:generation:success"));
            Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, spans.Root.Status);
            Assert.Empty(spans.Open);
        }

        [Fact]
        public async Task AFailedCall_LabelsItsSpansWithTheErrorTypeAndStatus()
        {
            Serve();
            _chat.ThenThrow(new RateLimitError());
            using var spans = new SpanRecorder();
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions()));

            await Assert.ThrowsAsync<RateLimitError>(() => resolved.ChatClient.GetResponseAsync("hi", resolved.Options));

            foreach (var span in new[] { spans.Root, spans.Single("chat code-model") })
            {
                Assert.Equal("RateLimitError", span.AttrString("error.type"));
                Assert.Equal(429, span.Attr("http.response.status_code"));
            }
        }

        [Fact]
        public async Task AStreamThatFailsAfterReportingUsage_TracksTheSpentTokens()
        {
            var fake = Serve();
            using var spans = new SpanRecorder();
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(new ResolveChatOptionsArgs
            {
                Key = Fixtures.ConfigKey,
                Context = Fixtures.UserContext,
                LinkedVariation = "v1",
                ChatClient = new UsageThenThrowChatClient(new RateLimitError()),
                Options = CodeOptions(),
            });

            await Assert.ThrowsAsync<RateLimitError>(async () =>
            {
                await foreach (var update in resolved.ChatClient.GetStreamingResponseAsync("hi", resolved.Options))
                {
                }
            });

            Assert.Equal(
                new[] { "$ld:ai:duration:total", "$ld:ai:generation:error", "$ld:ai:tokens:total", "$ld:ai:tokens:input", "$ld:ai:tokens:output" },
                AiEvents(fake).Select(e => e.Name).ToArray());
            Assert.Equal(5.0, fake.Events("$ld:ai:tokens:total").Single().Metric);
            Assert.Equal(2L, spans.Root.Attr("gen_ai.usage.input_tokens"));
            Assert.Equal("RateLimitError", spans.Root.AttrString("error.type"));
            Assert.Equal(429, spans.Root.Attr("http.response.status_code"));
            Assert.Empty(spans.Open);
        }

        [Fact]
        public async Task AStreamTheAppStopsReading_IsCancelledAndAbandoned_NeverASuccess()
        {
            var fake = Serve();
            using var spans = new SpanRecorder();
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(new ResolveChatOptionsArgs
            {
                Key = Fixtures.ConfigKey,
                Context = Fixtures.UserContext,
                LinkedVariation = "v1",
                ChatClient = new UsageThenThrowChatClient(null),
                Options = CodeOptions(),
            });

            await foreach (var update in resolved.ChatClient.GetStreamingResponseAsync("hi", resolved.Options))
            {
                break;
            }

            Assert.Single(fake.Events("$ld:ai:generation:error"));
            Assert.Single(fake.Events("$ld:ai:duration:total"));
            Assert.Empty(fake.Events("$ld:ai:generation:success"));
            Assert.Equal(5.0, Assert.Single(fake.Events("$ld:ai:tokens:total")).Metric);
            foreach (var span in new[] { spans.Root, spans.Single("chat code-model") })
            {
                Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, span.Status);
                Assert.Equal("cancelled", span.AttrString("error.type"));
                Assert.Equal(true, span.Attr("launchdarkly.run.cancelled"));
                Assert.Equal(true, span.Attr("launchdarkly.stream.abandoned"));
            }

            Assert.Empty(spans.Open);
        }

        [Theory]
        [InlineData("v1")]
        [InlineData("other-linked")]
        public async Task ARun_CarriesTheEnvironmentIdOfItsEvaluation(string linked)
        {
            var fake = Serve();
            fake.Hooks.Add(new LaunchDarkly.AI.Server.Internal.EnvironmentIdHook());
            fake.EnvironmentId = "env-123";
            using var spans = new SpanRecorder();

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions(), linked: linked));
            await resolved.ChatClient.GetResponseAsync("hi", resolved.Options);

            Assert.Equal("env-123", spans.Root.AttrString("launchdarkly.environment.id"));
            Assert.Equal("env-123", spans.Root.Event("feature_flag")!.Value.EventAttr("feature_flag.set.id"));
            Assert.Null(Assert.Single(spans.Named("chat ")).Attr("launchdarkly.environment.id"));
        }

        [Fact]
        public async Task TrackingThatThrows_NeverFailsTheCall()
        {
            var fake = Serve();
            fake.TrackThrows = true;
            _chat.ThenText("ok");
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions()));

            var response = await resolved.ChatClient.GetResponseAsync("hi", resolved.Options);

            Assert.Equal("ok", response.Text);
        }

        [Fact]
        public async Task DisposingTheWrappedClient_DoesNotDisposeTheAppsClient()
        {
            Serve();
            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions()));

            resolved.ChatClient.Dispose();

            Assert.Equal(0, _chat.Disposed);
        }

        [Theory]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(null, true)]
        public async Task ContentCapture_FollowsTheCallThenTheDefault(bool? call, bool expected)
        {
            Serve();
            _chat.ThenText("ok");
            using var spans = new SpanRecorder();

            var resolved = await ChatClientResolver.ResolveChatOptionsAsync(Args(CodeOptions(), capture: call));
            await resolved.ChatClient.GetResponseAsync("hi", resolved.Options);

            var chat = spans.Single("chat code-model");
            Assert.Equal(expected, chat.Attr("gen_ai.prompt.0.content") != null);
            Assert.Equal(expected, chat.Attr("gen_ai.completion.0.content") != null);
        }
    }

    /// <summary>A provider error that carries an HTTP status, as the OpenAI and Azure SDKs' errors do.</summary>
    internal sealed class RateLimitError : Exception
    {
        public RateLimitError()
            : base("rate limited")
        {
        }

        public int Status => 429;
    }

    /// <summary>
    /// Streams one update carrying usage (2 in, 3 out), then throws <c>error</c>, or, with no error,
    /// streams a second text update.
    /// </summary>
    internal sealed class UsageThenThrowChatClient : IChatClient
    {
        private readonly Exception? _error;

        public UsageThenThrowChatClient(Exception? error)
        {
            _error = error;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, System.Threading.CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] System.Threading.CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, new List<AIContent>
            {
                new TextContent("partial"),
                new UsageContent(new UsageDetails { InputTokenCount = 2, OutputTokenCount = 3, TotalTokenCount = 5 }),
            });
            if (_error != null)
            {
                throw _error;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "rest");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
