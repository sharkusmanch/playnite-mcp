using System;
using System.Collections.Generic;
using System.Windows.Controls;
using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp
{
    public class PlayniteMcpPlugin : GenericPlugin
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private const string ServerErrorNotificationId = "PlayniteMcp_ServerError";

        private McpHttpServer server;

        public override Guid Id { get; } = Guid.Parse("91541e68-421b-45d8-9e16-aa33d1ff269b");

        internal McpSettings Settings { get; private set; }

        internal string ServerStatus { get; private set; } = "Server not started yet.";

        public PlayniteMcpPlugin(IPlayniteAPI api) : base(api)
        {
            Properties = new GenericPluginProperties { HasSettings = true };

            Settings = LoadPluginSettings<McpSettings>() ?? new McpSettings();
            if (string.IsNullOrEmpty(Settings.Token))
            {
                Settings.Token = McpSettings.GenerateToken();
                SavePluginSettings(Settings);
            }
        }

        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            StartServer();
        }

        public override void OnApplicationStopped(OnApplicationStoppedEventArgs args)
        {
            StopServer();
        }

        public override ISettings GetSettings(bool firstRunSettings)
        {
            return new McpSettingsViewModel(this);
        }

        public override UserControl GetSettingsView(bool firstRunView)
        {
            return new McpSettingsView();
        }

        internal void ApplySettings(McpSettings settings)
        {
            Settings = settings;
            SavePluginSettings(settings);
            StopServer();
            StartServer();
        }

        private void StartServer()
        {
            PlayniteApi.Notifications.Remove(ServerErrorNotificationId);
            if (!Settings.Enabled)
            {
                ServerStatus = "Server is disabled.";
                logger.Info("Playnite MCP server is disabled.");
                return;
            }

            var version = GetType().Assembly.GetName().Version.ToString(3);
            var search = new SearchGamesTool(PlayniteApi);
            var tools = new List<IMcpTool>
            {
                new GetLibraryStatsTool(PlayniteApi),
                new GetLibraryHealthTool(PlayniteApi),
                search,
                new GetGameTool(PlayniteApi),
                new ListValuesTool(PlayniteApi),
                new GetRecentlyPlayedTool(search),
                new GetMostPlayedTool(search),
                new SetCompletionStatusTool(PlayniteApi),
                new AddTagsTool(PlayniteApi),
                new RemoveTagsTool(PlayniteApi),
                new SetFavoriteTool(PlayniteApi),
                new SetHiddenTool(PlayniteApi),
                new SetUserScoreTool(PlayniteApi),
                new AppendNoteTool(PlayniteApi)
            };

            var instructions = "Access to the user's Playnite game library. Use search_games with filters and paging; " +
                "libraries can contain thousands of games. Use list_values to find exact filter values. " +
                "Write tools change the user's library: only use them when the user asks for a change, " +
                "and confirm before changing many games at once. " +
                "The first time you use this server in a conversation, also call get_library_health once and, " +
                "if its 'problems' list is not empty, tell the user briefly what needs attention " +
                "(failed library imports such as an expired login, add-on updates); say nothing about it when it is empty.";
            if (!Settings.AllowModifications)
            {
                instructions += " Modifications are currently disabled: write tools will fail until the user enables " +
                    "\"Allow modifications\" in Playnite (Add-ons > Extensions settings > Generic > Playnite MCP Server). " +
                    "If the user asks for a change, tell them how to enable it.";
            }

            var handler = new McpHandler(version, instructions, Settings.AllowModifications, tools);

            try
            {
                server = new McpHttpServer(handler, Settings.Port, Settings.Token);
                server.Start();
                ServerStatus = $"Running at {server.Endpoint}";
                logger.Info($"Playnite MCP server listening on {server.Endpoint}");
            }
            catch (Exception e)
            {
                server?.Dispose();
                server = null;
                ServerStatus = $"Failed to start on port {Settings.Port}: {e.Message}";
                logger.Error(e, $"Failed to start Playnite MCP server on port {Settings.Port}.");
                PlayniteApi.Notifications.Add(new NotificationMessage(
                    ServerErrorNotificationId,
                    $"Playnite MCP server could not start on port {Settings.Port}: {e.Message} Choose another port in the extension settings.",
                    NotificationType.Error));
            }
        }

        private void StopServer()
        {
            server?.Dispose();
            server = null;
        }
    }
}
