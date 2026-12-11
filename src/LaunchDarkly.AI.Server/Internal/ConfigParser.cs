using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using LaunchDarkly.Sdk;

namespace LaunchDarkly.AI.Server.Internal
{
    /// <summary>
    /// Validates an AI Config flag variation and reads it into an <see cref="AiConfig"/> and its
    /// <see cref="VariationMeta"/>.
    /// </summary>
    internal static class ConfigParser
    {
        private static readonly HashSet<string> _roles = new HashSet<string>(StringComparer.Ordinal)
        {
            MessageRoles.System,
            MessageRoles.User,
            MessageRoles.Assistant,
        };

        /// <summary>
        /// Reads an enabled, valid variation for an invocation.
        /// </summary>
        /// <param name="key">The AI Config key.</param>
        /// <param name="variation">The variation the LaunchDarkly client returned; <see cref="LdValue.Null"/> when it returned the default.</param>
        /// <returns>The parsed config and its metadata.</returns>
        /// <exception cref="AiConfigNotFoundException">The variation is not a JSON object (the key does not exist, or evaluation fell back to the default).</exception>
        /// <exception cref="AiConfigDisabledException">The variation has no <c>_ldMeta</c>, or <c>_ldMeta.enabled</c> is not <see langword="true"/>.</exception>
        /// <exception cref="LdAiException">The variation is enabled but is not a valid AI Config.</exception>
        internal static (AiConfig Config, VariationMeta Meta) Parse(string key, LdValue variation)
        {
            var root = ToObject(key, variation);
            if (!TryGetObject(root, "_ldMeta", out var metaElement))
            {
                throw Disabled(key);
            }

            var meta = ParseMeta(metaElement);
            if (!meta.Enabled)
            {
                throw Disabled(key);
            }

            return (ParseConfig(key, root), meta);
        }

        /// <summary>
        /// Reads a variation without invoking anything, for <c>InspectConfigAsync</c>. Never
        /// throws for a missing, disabled or invalid variation: the reason is the result's error.
        /// </summary>
        /// <param name="key">The AI Config key.</param>
        /// <param name="variation">The variation the LaunchDarkly client returned.</param>
        /// <returns>The inspection result.</returns>
        internal static InspectResult Inspect(string key, LdValue variation)
        {
            try
            {
                var root = ToObject(key, variation);
                if (!TryGetObject(root, "_ldMeta", out var metaElement))
                {
                    throw NotFound(key);
                }

                var meta = ParseMeta(metaElement);
                if (!meta.Enabled)
                {
                    return new InspectResult { Enabled = false, Meta = meta };
                }

                return new InspectResult { Enabled = true, Config = ParseConfig(key, root), Meta = meta };
            }
            catch (LdAiException e)
            {
                return new InspectResult { Error = e };
            }
        }

        // -2^63 and 2^63, both exact as doubles.
        private const double LongMinAsDouble = -9223372036854775808.0;
        private const double LongMaxPlusOneAsDouble = 9223372036854775808.0;

        /// <summary>
        /// Reads the pinned model config version: a JSON number that is finite, integral (such as
        /// <c>3.0</c>) and in <see cref="long"/> range, or a string of integer text (<c>"3"</c>,
        /// <c>" 3 "</c>; not <c>"3.0"</c>). Anything else is absent.
        /// </summary>
        /// <param name="value">The raw <c>_ldMeta.modelVersion</c>.</param>
        /// <returns>The version, or <see langword="null"/>.</returns>
        internal static long? CoerceModelVersion(JsonElement value)
        {
            double number;
            switch (value.ValueKind)
            {
                case JsonValueKind.Number:
                    if (value.TryGetInt64(out var integer))
                    {
                        return integer;
                    }

                    // TryGetDouble never throws, where GetDouble can on .NET Framework (1e400).
                    if (!value.TryGetDouble(out number))
                    {
                        return null;
                    }

                    break;
                case JsonValueKind.String:
                    // Integer text only, so "3" and " 3 " are versions and "3.0" and "1.5" are not.
                    return long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : null;
                default:
                    return null;
            }

            // long.MaxValue rounds up to 2^63 as a double, so the range is checked against the exact
            // bounds -2^63 (in range) and 2^63 (out of range), and an out-of-range value is left out
            // rather than clamped.
            if (double.IsNaN(number) || double.IsInfinity(number) || Math.Floor(number) != number ||
                number < LongMinAsDouble || number >= LongMaxPlusOneAsDouble)
            {
                return null;
            }

            return (long)number;
        }

        private static JsonElement ToObject(string key, LdValue variation)
        {
            if (variation.Type != LdValueType.Object)
            {
                throw NotFound(key);
            }

            return ToJsonElement(variation);
        }

        /// <summary>
        /// A flag value as JSON. A number that is not finite is written as null: the client reads a
        /// flag number that overflows a double (1e400) as infinity, which JSON cannot carry and on
        /// which <see cref="LdValue.ToJsonString"/> throws. Null reads as absent or invalid, like any
        /// other unusable value, so the rest of the value is still read.
        /// </summary>
        /// <param name="value">The flag value.</param>
        /// <returns>The value as JSON.</returns>
        internal static JsonElement ToJsonElement(LdValue value)
        {
            var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteJson(writer, value);
            }

            using var document = JsonDocument.Parse(buffer.ToArray());
            return document.RootElement.Clone();
        }

        private static void WriteJson(Utf8JsonWriter writer, LdValue value)
        {
            switch (value.Type)
            {
                case LdValueType.Bool:
                    writer.WriteBooleanValue(value.AsBool);
                    break;
                case LdValueType.Number:
                    var number = value.AsDouble;
                    if (double.IsNaN(number) || double.IsInfinity(number))
                    {
                        writer.WriteNullValue();
                    }
                    else
                    {
                        writer.WriteNumberValue(number);
                    }

                    break;
                case LdValueType.String:
                    writer.WriteStringValue(value.AsString);
                    break;
                case LdValueType.Array:
                    writer.WriteStartArray();
                    foreach (var item in value.List)
                    {
                        WriteJson(writer, item);
                    }

                    writer.WriteEndArray();
                    break;
                case LdValueType.Object:
                    writer.WriteStartObject();
                    foreach (var entry in value.Dictionary)
                    {
                        writer.WritePropertyName(entry.Key);
                        WriteJson(writer, entry.Value);
                    }

                    writer.WriteEndObject();
                    break;
                default:
                    writer.WriteNullValue();
                    break;
            }
        }

        private static VariationMeta ParseMeta(JsonElement meta)
        {
            string? modelKey = null;
            if (meta.TryGetProperty("modelKey", out var rawKey) && rawKey.ValueKind == JsonValueKind.String)
            {
                var text = rawKey.GetString();
                modelKey = string.IsNullOrEmpty(text) ? null : text;
            }

            int? version = null;
            if (meta.TryGetProperty("version", out var rawVersion) && rawVersion.ValueKind == JsonValueKind.Number &&
                rawVersion.TryGetInt32(out var v))
            {
                version = v;
            }

            return new VariationMeta
            {
                Enabled = meta.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True,
                VariationKey = GetString(meta, "variationKey"),
                Version = version,
                Mode = GetString(meta, "mode"),
                ModelKey = modelKey,
                ModelVersion = meta.TryGetProperty("modelVersion", out var rawModelVersion)
                    ? CoerceModelVersion(rawModelVersion)
                    : null,
                ManagedInCode = meta.TryGetProperty("managedInCode", out var managed) &&
                    (managed.ValueKind == JsonValueKind.True || managed.ValueKind == JsonValueKind.False)
                    ? managed.ValueKind == JsonValueKind.True
                    : null,
            };
        }

        private static AiConfig ParseConfig(string key, JsonElement root)
        {
            if (!TryGetObject(root, "model", out var model) || GetString(model, "name") is not string modelName)
            {
                throw Invalid(key, "model.name is required and must be a string");
            }

            if (!TryGetObject(root, "provider", out var provider) || GetString(provider, "name") is not string providerName)
            {
                throw Invalid(key, "provider.name is required and must be a string");
            }

            var instructions = GetString(root, "instructions");
            var messages = ParseMessages(key, root);
            var hasClassifiers = root.TryGetProperty("classifiers", out var classifiers) &&
                classifiers.ValueKind == JsonValueKind.Array && classifiers.GetArrayLength() > 0;
            if (instructions is null && (messages is null || messages.Count == 0) && !hasClassifiers)
            {
                throw Invalid(key, "the config must have instructions or a non-empty messages array");
            }

            JsonElement? outputFormat = null;
            if (root.TryGetProperty("outputFormat", out var rawOutputFormat))
            {
                if (rawOutputFormat.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid(key, "outputFormat must be an object (JSON Schema)");
                }

                outputFormat = rawOutputFormat;
            }

            return new AiConfig(
                new ModelConfig(modelName)
                {
                    // Passed on as written; a non-string region is absent.
                    Region = GetString(model, "region"),
                    Parameters = GetDictionary(model, "parameters"),
                    Custom = GetDictionary(model, "custom"),
                },
                new ProviderConfig(providerName))
            {
                Key = key,
                Instructions = instructions,
                Messages = messages,
                Tools = ParseTools(key, root),
                JudgeConfiguration = root.TryGetProperty("judgeConfiguration", out var judges) &&
                    judges.ValueKind != JsonValueKind.Null
                    ? judges
                    : null,
                EvaluationMetricKey = GetString(root, "evaluationMetricKey"),
                OutputFormat = outputFormat,
            };
        }

        private static List<ConfigMessage>? ParseMessages(string key, JsonElement root)
        {
            if (!root.TryGetProperty("messages", out var raw) || raw.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (raw.ValueKind != JsonValueKind.Array)
            {
                throw Invalid(key, "messages must be an array");
            }

            var messages = new List<ConfigMessage>();
            var index = 0;
            foreach (var message in raw.EnumerateArray())
            {
                var role = message.ValueKind == JsonValueKind.Object ? GetString(message, "role") : null;
                if (role is null || !_roles.Contains(role))
                {
                    throw Invalid(key, $"messages[{index}] has an invalid role");
                }

                if (GetString(message, "content") is not string content)
                {
                    throw Invalid(key, $"messages[{index}].content must be a string");
                }

                messages.Add(new ConfigMessage(role, content));
                index++;
            }

            return messages;
        }

        private static Dictionary<string, ToolDefinition>? ParseTools(string key, JsonElement root)
        {
            if (!root.TryGetProperty("tools", out var raw) || raw.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (raw.ValueKind != JsonValueKind.Object)
            {
                throw Invalid(key, "tools must be an object");
            }

            var tools = new Dictionary<string, ToolDefinition>(StringComparer.Ordinal);
            foreach (var entry in raw.EnumerateObject())
            {
                var tool = entry.Value;
                if (tool.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid(key, $"tools.{entry.Name} must be an object");
                }

                if (GetString(tool, "name") is not string name)
                {
                    throw Invalid(key, $"tools.{entry.Name}.name must be a string");
                }

                if (GetString(tool, "type") != "function")
                {
                    throw Invalid(key, $"tools.{entry.Name}.type must be \"function\"");
                }

                if (!TryGetObject(tool, "parameters", out var parameters))
                {
                    throw Invalid(key, $"tools.{entry.Name}.parameters must be an object");
                }

                tools[entry.Name] = new ToolDefinition(name, parameters)
                {
                    Description = GetString(tool, "description"),
                    CustomParameters = tool.TryGetProperty("customParameters", out var custom) &&
                        custom.ValueKind != JsonValueKind.Null
                        ? custom
                        : null,
                };
            }

            return tools;
        }

        private static Dictionary<string, JsonElement>? GetDictionary(JsonElement parent, string name)
        {
            if (!TryGetObject(parent, name, out var element))
            {
                return null;
            }

            var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                result[property.Name] = property.Value;
            }

            return result;
        }

        private static bool TryGetObject(JsonElement parent, string name, out JsonElement value) =>
            parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;

        private static string? GetString(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static AiConfigNotFoundException NotFound(string key) =>
            new AiConfigNotFoundException(key, $"No AI Config variation was found for \"{key}\".");

        private static AiConfigDisabledException Disabled(string key) =>
            new AiConfigDisabledException(key, $"The AI Config \"{key}\" is not enabled for this context.");

        private static LdAiException Invalid(string key, string reason) =>
            new LdAiException($"Invalid AI Config \"{key}\": {reason}.");
    }
}
