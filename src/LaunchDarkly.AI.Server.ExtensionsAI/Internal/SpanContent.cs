using System;
using System.Collections.Generic;
using System.Linq;
using LaunchDarkly.AI.Server.Internal;
using Microsoft.Extensions.AI;

namespace LaunchDarkly.AI.Server.ExtensionsAI.Internal
{
    /// <summary>
    /// The text and finish reason a <c>chat</c> span records for a message or a response.
    /// </summary>
    internal static class SpanContent
    {
        // Provider words that differ from the finish-reason vocabulary (stop, length,
        // content_filter, tool_calls, error), compared lower-cased. Any other word passes through.
        private static readonly Dictionary<string, string> _finishReasons = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["end_turn"] = "stop",
            ["stop_sequence"] = "stop",
            ["max_tokens"] = "length",
            ["tool_use"] = "tool_calls",
            ["refusal"] = "content_filter",
            ["stop"] = "stop",
            ["length"] = "length",
            ["tool_calls"] = "tool_calls",
            ["content_filter"] = "content_filter",
            ["function_call"] = "tool_calls",
        };

        /// <summary>
        /// The flattened text of some content: text parts contribute their text, a tool call
        /// becomes <c>{"name":...,"arguments":...}</c> as compact JSON, and a tool result its result,
        /// unchanged when it is a string and as JSON otherwise. The parts are joined with a newline,
        /// and empty ones are dropped.
        /// </summary>
        /// <param name="contents">The content parts.</param>
        /// <returns>The text.</returns>
        internal static string Flatten(IEnumerable<AIContent> contents)
        {
            var parts = new List<string>();
            foreach (var content in contents)
            {
                var text = content switch
                {
                    TextContent t => t.Text,
                    FunctionCallContent call => Telemetry.ToolCallAttribute(call.Arguments == null
                        ? new Dictionary<string, object?> { ["name"] = call.Name }
                        : new Dictionary<string, object?> { ["name"] = call.Name, ["arguments"] = call.Arguments }),
                    FunctionResultContent result => Telemetry.ToolCallAttribute(result.Result),
                    _ => null,
                };
                if (!string.IsNullOrEmpty(text))
                {
                    parts.Add(text!);
                }
            }

            return string.Join("\n", parts);
        }

        /// <summary>The flattened text of every message of a response.</summary>
        /// <param name="response">The response.</param>
        /// <returns>The text.</returns>
        internal static string Flatten(ChatResponse response) => Flatten(response.Messages.SelectMany(m => m.Contents));

        /// <summary>
        /// The <c>gen_ai.response.finish_reasons</c> value of a response: a one-member list, or
        /// <see langword="null"/> (write nothing) when the response gives no reason.
        /// </summary>
        /// <param name="response">The response.</param>
        /// <returns>The list, or <see langword="null"/>.</returns>
        internal static string[]? FinishReasons(ChatResponse response)
        {
            var reason = response.FinishReason?.Value;
            if (string.IsNullOrEmpty(reason))
            {
                return null;
            }

            return new[] { _finishReasons.TryGetValue(reason!.ToLowerInvariant(), out var mapped) ? mapped : reason! };
        }
    }
}
