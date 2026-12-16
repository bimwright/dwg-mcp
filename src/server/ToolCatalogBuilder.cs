using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using ModelContextProtocol.Server;
using Bimwright.Dwg.Plugin;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Server
{
    /// <summary>
    /// Builds the plugin tool-catalog payload from the tool classes registered
    /// for this process. Every entry is an MCP tool the client can call.
    /// </summary>
    public static class ToolCatalogBuilder
    {
        public const int TimeoutSeconds = 30;
        public const int MaxFullDescriptionLength = 4096;

        public static JObject Build(IEnumerable<Type> toolTypes, bool enableSendCode = true, bool readOnly = false)
        {
            var tools = new List<JObject>();
            if (toolTypes != null)
            {
                foreach (var type in toolTypes)
                {
                    if (type == null)
                        continue;
                    foreach (var method in SendCodePolicy.ExposedMethods(type, enableSendCode))
                    {
                        var tool = method.GetCustomAttribute<McpServerToolAttribute>();
                        if (tool == null || string.IsNullOrWhiteSpace(tool.Name) || (readOnly && !tool.ReadOnly))
                            continue;
                        var rawDescription = method.GetCustomAttribute<DescriptionAttribute>()?.Description;
                        var fullDescription = NormalizeFullDescription(rawDescription);
                        var entry = new JObject
                        {
                            ["name"] = tool.Name,
                            ["description"] = rawDescription ?? string.Empty,
                            ["source"] = "built-in",
                            ["timeout_seconds"] = tool.Name == "dwg_open_drawing" ? DrawingSessionContract.OpenTimeoutSeconds : TimeoutSeconds
                        };
                        if (fullDescription != null)
                            entry["full_description_en"] = fullDescription;
                        entry["parameters_schema"] = BuildParametersSchema(method);
                        tools.Add(entry);
                    }
                }
            }

            tools.Sort((a, b) => string.Compare(a.Value<string>("name"), b.Value<string>("name"), StringComparison.OrdinalIgnoreCase));
            return new JObject
            {
                ["schema_version"] = 1,
                ["tools"] = new JArray(tools)
            };
        }

        internal static string NormalizeFullDescription(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;
            var normalized = string.Join(" ", value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            if (normalized.Length <= MaxFullDescriptionLength)
                return normalized;
            var cut = MaxFullDescriptionLength - 1;
            if (cut > 0 && char.IsHighSurrogate(normalized[cut - 1]))
                cut--;
            return normalized.Substring(0, cut).TrimEnd() + "…";
        }

        internal static JObject BuildParametersSchema(MethodInfo method)
        {
            var properties = new JObject();
            var required = new JArray();

            if (method != null)
            {
                foreach (var param in method.GetParameters())
                {
                    if (ShouldSkipParameter(param))
                        continue;

                    var propSchema = BuildParameterSchema(param);
                    properties[param.Name] = propSchema;

                    var isNullable = Nullable.GetUnderlyingType(param.ParameterType) != null;
                    if (!param.IsOptional && !param.HasDefaultValue && !isNullable)
                        required.Add(param.Name);
                }
            }

            var schema = new JObject
            {
                ["type"] = "object",
                ["properties"] = properties
            };
            if (required.Count > 0)
                schema["required"] = required;
            return schema;
        }

        private static bool ShouldSkipParameter(ParameterInfo param)
        {
            var type = param.ParameterType;
            if (type == typeof(CancellationToken))
                return true;
            if (typeof(McpServer).IsAssignableFrom(type))
                return true;
            return false;
        }

        private static JObject BuildParameterSchema(ParameterInfo param)
        {
            var schema = BuildTypeSchema(param.ParameterType);
            var description = param.GetCustomAttribute<DescriptionAttribute>()?.Description;
            if (!string.IsNullOrWhiteSpace(description))
                schema["description"] = description;

            if (param.HasDefaultValue && param.DefaultValue != null && !DBNull.Value.Equals(param.DefaultValue))
            {
                var underlying = Nullable.GetUnderlyingType(param.ParameterType) ?? param.ParameterType;
                schema["default"] = underlying.IsEnum
                    ? new JValue(param.DefaultValue.ToString())
                    : JToken.FromObject(param.DefaultValue);
            }

            return schema;
        }

        private static JObject BuildTypeSchema(Type rawType)
        {
            var type = Nullable.GetUnderlyingType(rawType) ?? rawType;
            var schema = new JObject();

            if (type == typeof(string) || type == typeof(char) || type == typeof(Guid) || type == typeof(DateTime) || type == typeof(DateTimeOffset))
            {
                schema["type"] = "string";
                return schema;
            }
            if (type == typeof(bool))
            {
                schema["type"] = "boolean";
                return schema;
            }
            if (type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort)
                || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong))
            {
                schema["type"] = "integer";
                return schema;
            }
            if (type == typeof(float) || type == typeof(double) || type == typeof(decimal))
            {
                schema["type"] = "number";
                return schema;
            }
            if (type.IsEnum)
            {
                schema["type"] = "string";
                schema["enum"] = new JArray(Enum.GetNames(type));
                return schema;
            }
            if (type == typeof(JsonElement))
            {
                schema["type"] = "any";
                return schema;
            }
            if (TryGetSequenceElementType(type, out var elementType))
            {
                schema["type"] = "array";
                schema["items"] = BuildTypeSchema(elementType);
                return schema;
            }

            schema["type"] = "object";
            return schema;
        }

        private static bool TryGetSequenceElementType(Type type, out Type elementType)
        {
            if (type.IsArray)
            {
                elementType = type.GetElementType();
                return elementType != null;
            }
            if (type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type))
            {
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                {
                    elementType = type.GetGenericArguments()[0];
                    return true;
                }
                foreach (var iface in type.GetInterfaces())
                {
                    if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    {
                        elementType = iface.GetGenericArguments()[0];
                        return true;
                    }
                }
            }
            elementType = null;
            return false;
        }
    }
}
