using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace LaunchDarkly.AI.Server.Internal
{
    /// <summary>
    /// Normalizes a handler's raw token counts into a <see cref="TokenUsage"/>.
    /// </summary>
    internal static class UsageParser
    {
        // Every accepted spelling of the two cache fields, Anthropic's and Bedrock Converse's.
        // An unlisted spelling would silently read as zero and shrink the input.
        private static readonly string[] _cacheRead = { "cache_read_input_tokens", "cacheReadInputTokens" };
        private static readonly string[] _cacheCreation =
        {
            "cache_creation_input_tokens", "cacheCreationInputTokens", "cacheWriteInputTokens",
        };

        // Tried in order; the first row whose input and output keys are both present wins. Cache
        // tokens fold into input whichever provider row wins. The fold is provider-blind, so a
        // handler returns either raw usage with its cache fields, or an input that already
        // includes cache without them.
        private static readonly (string Input, string Output, bool FoldsCache)[] _rows =
        {
            ("input_tokens", "output_tokens", true),
            ("inputTokens", "outputTokens", true),
            ("input", "output", false),
        };

        /// <summary>
        /// Reads the first complete input and output pair, folds every cache spelling into input,
        /// and computes the total. Unknown or missing usage gives zeros.
        /// </summary>
        /// <param name="raw">The handler's usage, or <see langword="null"/>.</param>
        /// <returns>The normalized counts.</returns>
        internal static TokenUsage Parse(IReadOnlyDictionary<string, object?>? raw)
        {
            if (raw is null)
            {
                return new TokenUsage();
            }

            foreach (var (inputKey, outputKey, foldsCache) in _rows)
            {
                if (!raw.ContainsKey(inputKey) || !raw.ContainsKey(outputKey))
                {
                    continue;
                }

                var uncached = NumberOrZero(raw[inputKey]);
                var cacheReadKeys = foldsCache ? _cacheRead : null;
                var cacheCreationKeys = foldsCache ? _cacheCreation : null;
                var cacheRead = Sum(raw, cacheReadKeys);
                var cacheCreation = Sum(raw, cacheCreationKeys);
                var input = uncached + cacheRead + cacheCreation;
                var output = NumberOrZero(raw[outputKey]);
                var hasDetails = Any(raw, cacheReadKeys) || Any(raw, cacheCreationKeys);
                return new TokenUsage
                {
                    Input = input,
                    Output = output,
                    Total = input + output,
                    InputDetails = hasDetails
                        ? new InputTokenDetails { Uncached = uncached, CacheRead = cacheRead, CacheCreation = cacheCreation }
                        : null,
                };
            }

            return new TokenUsage();
        }

        private static long Sum(IReadOnlyDictionary<string, object?> raw, string[]? keys)
        {
            long sum = 0;
            if (keys != null)
            {
                foreach (var key in keys)
                {
                    if (raw.TryGetValue(key, out var value))
                    {
                        sum += NumberOrZero(value);
                    }
                }
            }

            return sum;
        }

        private static bool Any(IReadOnlyDictionary<string, object?> raw, string[]? keys)
        {
            if (keys != null)
            {
                foreach (var key in keys)
                {
                    if (raw.ContainsKey(key))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // -2^63 and 2^63, both exact as doubles.
        private const double LongMinAsDouble = -9223372036854775808.0;
        private const double LongMaxPlusOneAsDouble = 9223372036854775808.0;

        /// <summary>
        /// Reads a count from any numeric type, a numeric JSON value or a numeric string.
        /// Anything else, and a value that is not finite or is out of <see cref="long"/> range, is zero.
        /// </summary>
        /// <param name="value">The raw count.</param>
        /// <returns>The count, truncated to a whole number.</returns>
        internal static long NumberOrZero(object? value)
        {
            double number;
            switch (value)
            {
                case null:
                    return 0;
                case long l:
                    return l;
                case int i:
                    return i;
                case JsonElement element when element.ValueKind == JsonValueKind.Number:
                    if (element.TryGetInt64(out var whole))
                    {
                        return whole;
                    }

                    // TryGetDouble never throws, where GetDouble can on .NET Framework (1e400).
                    if (!element.TryGetDouble(out number))
                    {
                        return 0;
                    }

                    break;
                case string text:
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                    {
                        return 0;
                    }

                    break;
                case bool:
                    return 0;
                case IConvertible convertible:
                    try
                    {
                        number = convertible.ToDouble(CultureInfo.InvariantCulture);
                    }
                    catch (Exception e) when (e is FormatException || e is InvalidCastException || e is OverflowException)
                    {
                        return 0;
                    }

                    break;
                default:
                    return 0;
            }

            // long.MaxValue rounds up to 2^63 as a double, so the range is checked against the exact
            // bounds -2^63 (in range) and 2^63 (out of range); comparing with long.MaxValue would let
            // 2^63 through to an overflowing cast.
            if (double.IsNaN(number) || double.IsInfinity(number) || number < LongMinAsDouble || number >= LongMaxPlusOneAsDouble)
            {
                return 0;
            }

            return (long)number;
        }
    }
}
