using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Playnite.SDK;

namespace PlayniteMcp.Mcp
{
    /// <summary>Dispatches MCP JSON-RPC messages. Transport-agnostic.</summary>
    public class McpHandler
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        // Newest first; we echo the client's version if we know it, otherwise offer the newest.
        private static readonly string[] supportedProtocolVersions = { "2025-06-18", "2025-03-26", "2024-11-05" };

        public const string WritesDisabledMessage =
            "Modifications are disabled. Ask the user to enable \"Allow modifications\" in Playnite: " +
            "Add-ons > Extensions settings > Generic > Playnite MCP Server, Permissions tab, then save. No changes were made.";

        public const string ReadOnlyAccessMessage =
            "This connection uses the read-only access token, so it cannot change the library. " +
            "Use the full-access token from the Playnite MCP Server settings (Access tab) to make changes. No changes were made.";

        private const string ReadOnlyAccessNote = "[Disabled: this connection uses the read-only access token.] ";

        private const string WritesDisabledNote =
            "[Disabled: requires \"Allow modifications\" in the Playnite MCP Server extension settings.] ";

        public const string GameControlDisabledMessage =
            "Game control is disabled. Ask the user to enable \"Allow game control\" in Playnite: " +
            "Add-ons > Extensions settings > Generic > Playnite MCP Server, Permissions tab, then save. Nothing was installed, uninstalled or started.";

        public const string GameControlAndWritesDisabledMessage =
            "Game control is disabled. Ask the user to enable both \"Allow modifications\" and \"Allow game control\" in Playnite: " +
            "Add-ons > Extensions settings > Generic > Playnite MCP Server, Permissions tab, then save. Nothing was installed, uninstalled or started.";

        private const string GameControlDisabledNote =
            "[Disabled: requires \"Allow game control\" in the Playnite MCP Server extension settings.] ";

        private const string GameControlAndWritesDisabledNote =
            "[Disabled: requires \"Allow modifications\" and \"Allow game control\" in the Playnite MCP Server extension settings.] ";

        public const string ExtensionActionsDisabledMessage =
            "Extension actions are disabled. Ask the user to enable \"Allow extension actions\" in Playnite: " +
            "Add-ons > Extensions settings > Generic > Playnite MCP Server, Permissions tab, then save. Nothing was run.";

        public const string ExtensionActionsAndWritesDisabledMessage =
            "Extension actions are disabled. Ask the user to enable both \"Allow modifications\" and \"Allow extension actions\" in Playnite: " +
            "Add-ons > Extensions settings > Generic > Playnite MCP Server, Permissions tab, then save. Nothing was run.";

        private const string ExtensionActionsDisabledNote =
            "[Disabled: requires \"Allow extension actions\" in the Playnite MCP Server extension settings.] ";

        private const string ExtensionActionsAndWritesDisabledNote =
            "[Disabled: requires \"Allow modifications\" and \"Allow extension actions\" in the Playnite MCP Server extension settings.] ";

        public const string IntegrationsDisabledMessage =
            "Extension integrations are disabled. Ask the user to enable \"Allow extension integrations\" in Playnite: " +
            "Add-ons > Extensions settings > Generic > Playnite MCP Server, Permissions tab, then save. Nothing was run.";

        public const string IntegrationsAndWritesDisabledMessage =
            "Extension integrations are disabled. Ask the user to enable both \"Allow modifications\" and \"Allow extension integrations\" in Playnite: " +
            "Add-ons > Extensions settings > Generic > Playnite MCP Server, Permissions tab, then save. Nothing was run.";

        private const string IntegrationsDisabledNote =
            "[Disabled: requires \"Allow extension integrations\" in the Playnite MCP Server extension settings.] ";

        private const string IntegrationsAndWritesDisabledNote =
            "[Disabled: requires \"Allow modifications\" and \"Allow extension integrations\" in the Playnite MCP Server extension settings.] ";

        private readonly string serverVersion;
        private readonly string instructions;
        private readonly bool allowWrites;
        private readonly bool allowGameControl;
        private readonly bool allowExtensionActions;
        private readonly bool allowExtensionIntegrations;
        private readonly IMcpToolSource extraTools;
        private readonly Dictionary<string, IMcpTool> builtIn;
        private readonly Lazy<Dictionary<string, IMcpTool>> allTools;

        /// <param name="extraTools">Tools found later (extension integrations). Asked for on the first request that needs them, so
        /// finding them never delays the server's start. A name a tool already has is skipped.</param>
        public McpHandler(string serverVersion, string instructions, bool allowWrites, IEnumerable<IMcpTool> tools, bool allowGameControl = false,
            bool allowExtensionActions = false, bool allowExtensionIntegrations = false, IMcpToolSource extraTools = null)
        {
            this.serverVersion = serverVersion;
            this.instructions = instructions;
            this.allowWrites = allowWrites;
            this.allowGameControl = allowGameControl;
            this.allowExtensionActions = allowExtensionActions;
            this.allowExtensionIntegrations = allowExtensionIntegrations;
            this.extraTools = extraTools;
            builtIn = tools.ToDictionary(t => t.Name);
            allTools = new Lazy<Dictionary<string, IMcpTool>>(CombineTools);
        }

        private Dictionary<string, IMcpTool> tools => allTools.Value;

        private Dictionary<string, IMcpTool> CombineTools()
        {
            if (extraTools == null)
            {
                return builtIn;
            }

            var combined = new Dictionary<string, IMcpTool>(builtIn);
            foreach (var tool in extraTools.Tools ?? new List<IMcpTool>())
            {
                if (combined.ContainsKey(tool.Name))
                {
                    logger.Warn($"MCP: skipped a second tool named {tool.Name}.");
                    continue;
                }

                combined.Add(tool.Name, tool);
            }

            return combined;
        }

        /// <summary>Why a tool is disabled for this connection, as a note before its description; null when it can run.</summary>
        private string DisabledNote(IMcpTool tool, bool canWrite)
        {
            if (!(tool is IMcpWriteTool))
            {
                return null;
            }

            if (!canWrite)
            {
                return ReadOnlyAccessNote;
            }

            if (tool is IMcpIntegrationWriteTool)
            {
                return allowExtensionIntegrations
                    ? (allowWrites ? null : WritesDisabledNote)
                    : (allowWrites ? IntegrationsDisabledNote : IntegrationsAndWritesDisabledNote);
            }

            if (tool is IMcpExtensionActionTool)
            {
                return allowExtensionActions
                    ? (allowWrites ? null : WritesDisabledNote)
                    : (allowWrites ? ExtensionActionsDisabledNote : ExtensionActionsAndWritesDisabledNote);
            }

            var control = tool is IMcpGameControlTool;
            if (!allowWrites)
            {
                return control && !allowGameControl ? GameControlAndWritesDisabledNote : WritesDisabledNote;
            }

            return control && !allowGameControl ? GameControlDisabledNote : null;
        }

        /// <summary>
        /// Handles a single JSON-RPC message. Returns the response object, or null for notifications.
        /// </summary>
        /// <param name="canWrite">False for connections that authenticated with the read-only token.</param>
        public JObject Handle(JObject message, bool canWrite = true)
        {
            var id = message["id"];
            var isNotification = id == null;
            var methodToken = message["method"];
            if (methodToken != null && methodToken.Type != JTokenType.String)
            {
                return isNotification ? null : Error(id, -32600, "Invalid request: method must be a string");
            }

            var method = (string)methodToken;
            if (method == null)
            {
                // A response from the client (we never send requests) - nothing to do.
                return isNotification ? null : Error(id, -32600, "Invalid request: missing method");
            }

            if (isNotification)
            {
                return null;
            }

            try
            {
                var parameters = message["params"] as JObject ?? new JObject();
                switch (method)
                {
                    case "initialize":
                        return Result(id, Initialize(parameters, canWrite));
                    case "ping":
                        return Result(id, new JObject());
                    case "tools/list":
                        return Result(id, ListTools(canWrite));
                    case "tools/call":
                        return Result(id, CallTool(parameters, canWrite));
                    default:
                        return Error(id, -32601, $"Method not found: {method}");
                }
            }
            catch (JsonRpcException e)
            {
                return Error(id, e.Code, e.Message);
            }
            catch (Exception e)
            {
                logger.Error(e, $"MCP method {method} failed.");
                return Error(id, -32603, "Internal error: " + e.Message);
            }
        }

        private JObject Initialize(JObject parameters, bool canWrite)
        {
            var requested = parameters["protocolVersion"]?.Type == JTokenType.String ? (string)parameters["protocolVersion"] : null;
            var version = supportedProtocolVersions.Contains(requested) ? requested : supportedProtocolVersions[0];

            return new JObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JObject
                {
                    ["tools"] = new JObject { ["listChanged"] = false }
                },
                ["serverInfo"] = new JObject
                {
                    ["name"] = "playnite",
                    ["version"] = serverVersion
                },
                ["instructions"] = canWrite ? AllInstructions() : AllInstructions() + " This connection uses the read-only access token: write tools will refuse to run."
            };
        }

        private string AllInstructions()
        {
            var extra = extraTools?.Instructions;
            return string.IsNullOrEmpty(extra) ? instructions : instructions + " " + extra;
        }

        private JObject ListTools(bool canWrite)
        {
            var list = new JArray();
            foreach (var tool in tools.Values)
            {
                // Write tools stay listed when disabled so the model can tell the user how to enable them.
                list.Add(new JObject
                {
                    ["name"] = tool.Name,
                    ["description"] = DisabledNote(tool, canWrite) + tool.Description,
                    // Tools share one schema instance; adding it to the array would re-parent it.
                    ["inputSchema"] = tool.InputSchema.DeepClone(),
                    ["annotations"] = new JObject { ["readOnlyHint"] = !(tool is IMcpWriteTool) }
                });
            }

            return new JObject { ["tools"] = list };
        }

        private JObject CallTool(JObject parameters, bool canWrite)
        {
            var nameToken = parameters["name"];
            if (nameToken != null && nameToken.Type != JTokenType.String && nameToken.Type != JTokenType.Null)
            {
                throw new JsonRpcException(-32602, "Invalid params: 'name' must be a string.");
            }

            var name = (string)nameToken;
            if (name == null || !tools.TryGetValue(name, out var tool))
            {
                throw new JsonRpcException(-32602, $"Unknown tool: {name}");
            }

            if (tool is IMcpWriteTool && !canWrite)
            {
                return ToolResult(ReadOnlyAccessMessage, isError: true);
            }

            if (tool is IMcpGameControlTool && !allowGameControl)
            {
                return ToolResult(allowWrites ? GameControlDisabledMessage : GameControlAndWritesDisabledMessage, isError: true);
            }

            if (tool is IMcpExtensionActionTool && !allowExtensionActions)
            {
                return ToolResult(allowWrites ? ExtensionActionsDisabledMessage : ExtensionActionsAndWritesDisabledMessage, isError: true);
            }

            if (tool is IMcpIntegrationWriteTool && !allowExtensionIntegrations)
            {
                return ToolResult(allowWrites ? IntegrationsDisabledMessage : IntegrationsAndWritesDisabledMessage, isError: true);
            }

            if (tool is IMcpWriteTool && !allowWrites)
            {
                return ToolResult(tool is IMcpGameControlTool ? GameControlAndWritesDisabledMessage : WritesDisabledMessage, isError: true);
            }

            // A non-object here must not fall back to {}: the tool would run as if no filter was given.
            var argumentsToken = parameters["arguments"];
            if (argumentsToken != null && argumentsToken.Type != JTokenType.Null && argumentsToken.Type != JTokenType.Object)
            {
                throw new JsonRpcException(-32602, "Invalid params: 'arguments' must be an object.");
            }

            var arguments = argumentsToken as JObject ?? new JObject();

            // Other extensions validate their own arguments against their own schemas.
            if (!(tool is IMcpIntegrationTool))
            {
                // Report typos instead of silently ignoring a filter the model thinks it applied.
                var known = (tool.InputSchema["properties"] as JObject)?.Properties().Select(p => p.Name).ToList() ?? new List<string>();
                var unknown = arguments.Properties().Select(p => p.Name).Where(n => !known.Contains(n)).ToList();
                if (unknown.Count > 0)
                {
                    return ToolResult(
                        $"Unknown argument(s): {string.Join(", ", unknown)}. Valid arguments: {string.Join(", ", known)}.",
                        isError: true);
                }
            }

            try
            {
                var result = tool.Execute(arguments);
                var json = JsonConvert.SerializeObject(result, Formatting.None);
                return ToolResult(json, isError: false);
            }
            catch (McpToolException e)
            {
                return ToolResult(e.Message, isError: true);
            }
            catch (Exception e)
            {
                logger.Error(e, $"MCP tool {name} failed.");
                return ToolResult("Tool failed: " + e.Message, isError: true);
            }
        }

        private static JObject ToolResult(string text, bool isError)
        {
            return new JObject
            {
                ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = text } },
                ["isError"] = isError
            };
        }

        private static JObject Result(JToken id, JToken result)
        {
            return new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }

        public static JObject Error(JToken id, int code, string message)
        {
            return new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id ?? JValue.CreateNull(),
                ["error"] = new JObject { ["code"] = code, ["message"] = message }
            };
        }

        private class JsonRpcException : Exception
        {
            public int Code { get; }

            public JsonRpcException(int code, string message) : base(message)
            {
                Code = code;
            }
        }
    }
}
