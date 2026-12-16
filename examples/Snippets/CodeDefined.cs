// The code-defined prompt samples in the README files. See QuickStart.cs for how samples work.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LaunchDarkly.AI.Server;
using LaunchDarkly.AI.Server.ExtensionsAI;
using LaunchDarkly.Sdk;
using Microsoft.Extensions.AI;

namespace LaunchDarkly.AI.Examples.Snippets
{
    internal static class CodeDefined
    {
        internal static async Task ChatOptionsAsync(IChatClient chatClient, string question)
        {
            // snippet: resolve-chat-options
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
            // end-snippet
            Console.WriteLine(response.Text);
        }

        internal static async Task PromptAsync(Func<string, string, string, Task<(string Text, long Input, long Output)>> callProvider, string question)
        {
            // snippet: resolve-prompt
            // The app's own prompt and model, linked to an AI Config with ldcli. The app calls its provider itself.
            var resolved = await LdAi.ResolvePromptAsync(new ResolvePromptArgs
            {
                Key = "my-ai-config",
                Context = Context.New("user-123"),
                LinkedVariation = "code",
                Prompt = new Prompt("You answer questions about feature flags."),
                Model = "gpt-4o-mini",
            });

            // TrackAsync brackets the provider call: one tracked run on the served variation.
            // The second argument reads the response's token counts and text; without it no tokens are tracked.
            var answer = await resolved.TrackAsync(
                _ => callProvider(resolved.Prompt.Text!, resolved.Model!, question),
                result => new TrackedOutput { Text = result.Text, Usage = new TokenUsage { Input = result.Input, Output = result.Output } },
                input: question);
            // end-snippet
            Console.WriteLine(answer.Text);
        }
    }
}
