using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PlayniteMcp.Mcp
{
    public interface IMcpTool
    {
        string Name { get; }
        string Description { get; }

        /// <summary>JSON Schema of the tool's arguments object.</summary>
        JObject InputSchema { get; }

        /// <summary>Runs the tool and returns a JSON-serializable result.</summary>
        object Execute(JObject arguments);
    }

    /// <summary>A tool that modifies the library; only offered when modifications are allowed.</summary>
    public interface IMcpWriteTool : IMcpTool
    {
    }

    /// <summary>
    /// A tool that acts on the PC (installs, uninstalls or starts games); needs "Allow game control" as well as
    /// "Allow modifications" and the full-access token.
    /// </summary>
    public interface IMcpGameControlTool : IMcpWriteTool
    {
    }

    /// <summary>
    /// A tool that runs other extensions' menu items; needs "Allow extension actions" as well as "Allow modifications"
    /// and the full-access token.
    /// </summary>
    public interface IMcpExtensionActionTool : IMcpWriteTool
    {
    }

    /// <summary>
    /// A tool another extension offers through an extension integration. Its arguments are passed on unchecked:
    /// validating them against the schema is the extension's job.
    /// </summary>
    public interface IMcpIntegrationTool : IMcpTool
    {
    }

    /// <summary>
    /// An extension integration's write tool; needs "Allow extension integrations" as well as "Allow modifications" and
    /// the full-access token.
    /// </summary>
    public interface IMcpIntegrationWriteTool : IMcpIntegrationTool, IMcpWriteTool
    {
    }

    /// <summary>Tools found after the server was created (other extensions' integrations), and what to tell clients about them.</summary>
    public interface IMcpToolSource
    {
        /// <summary>May block until the tools are known.</summary>
        IReadOnlyList<IMcpTool> Tools { get; }

        /// <summary>Appended to the server instructions; may be empty. May block like <see cref="Tools"/>.</summary>
        string Instructions { get; }
    }

    /// <summary>A tool result that is already JSON text; serialized as is, without being parsed and written again.</summary>
    [JsonConverter(typeof(RawJsonConverter))]
    public sealed class RawJson
    {
        public RawJson(string json)
        {
            Json = json;
        }

        public string Json { get; }
    }

    public class RawJsonConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => objectType == typeof(RawJson);

        public override bool CanRead => false;

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer) =>
            throw new NotSupportedException();

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => writer.WriteRawValue(((RawJson)value).Json);
    }

    /// <summary>Thrown by tools for invalid input; reported back to the model as a tool error.</summary>
    public class McpToolException : System.Exception
    {
        public McpToolException(string message) : base(message) { }
    }
}
