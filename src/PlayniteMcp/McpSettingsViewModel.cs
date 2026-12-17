using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Playnite.SDK;

namespace PlayniteMcp
{
    /// <summary>Backs the settings view; edits a copy of the settings until Playnite saves them.</summary>
    public class McpSettingsViewModel : ObservableObject, ISettings
    {
        private readonly PlayniteMcpPlugin plugin;

        private bool enabled;
        private int port;
        private string listenAddress;
        private bool allowRemoteFullAccess;
        private string token;
        private string readOnlyToken;
        private bool allowModifications;
        private bool allowGameControl;
        private bool allowExtensionActions;
        private bool allowExtensionIntegrations;
        private string defaultSteamLibrary;
        private int maxChangesPerHour;

        public McpSettingsViewModel(PlayniteMcpPlugin plugin)
        {
            this.plugin = plugin;
            Load(plugin.Settings);

            CopyTokenCommand = new RelayCommand(() => Copy(Token));
            CopyClaudeCommandCommand = new RelayCommand(() => Copy(ClaudeCommand));
            CopyClaudeDesktopConfigCommand = new RelayCommand(() => Copy(ClaudeDesktopConfig));
            CopyJsonConfigCommand = new RelayCommand(() => Copy(JsonConfig));
            CopyUrlAclCommand = new RelayCommand(() => Copy(UrlAclCommand));
            CopyFirewallCommand = new RelayCommand(() => Copy(FirewallCommand));
            RegenerateTokenCommand = new RelayCommand(() => Token = McpSettings.GenerateToken());
            CopyReadOnlyTokenCommand = new RelayCommand(() => Copy(ReadOnlyToken));
            RegenerateReadOnlyTokenCommand = new RelayCommand(() => ReadOnlyToken = McpSettings.GenerateToken());
        }

        public bool Enabled
        {
            get => enabled;
            set => SetValue(ref enabled, value);
        }

        public int Port
        {
            get => port;
            set => SetValue(ref port, value, nameof(Port), nameof(Endpoint), nameof(ClaudeCommand), nameof(ClaudeDesktopConfig), nameof(JsonConfig), nameof(UrlAclCommand), nameof(FirewallCommand), nameof(RemoteEndpoints));
        }

        public string ListenAddress
        {
            get => listenAddress;
            set => SetValue(ref listenAddress, value, nameof(ListenAddress), nameof(IsRemote), nameof(RemoteEndpoints), nameof(UrlAclCommand), nameof(FirewallCommand));
        }

        public bool AllowRemoteFullAccess
        {
            get => allowRemoteFullAccess;
            set => SetValue(ref allowRemoteFullAccess, value);
        }

        /// <summary>Whether the chosen address lets other machines connect; the view then shows the setup commands and a warning.</summary>
        public bool IsRemote => PlayniteMcp.ListenAddress.NormalizeList(ListenAddress) != null && !PlayniteMcp.ListenAddress.IsLocal(ListenAddress);

        /// <summary>The URLs other machines use, for the view.</summary>
        public string RemoteEndpoints => string.Join("   ", PlayniteMcp.ListenAddress.Remote(PlayniteMcp.ListenAddress.NormalizeList(ListenAddress)).Select(a => a == PlayniteMcp.ListenAddress.All
            ? $"http://<any address of this PC>:{Port}/mcp"
            : $"http://{a}:{Port}/mcp"));

        public string UrlAclCommand => string.Join(Environment.NewLine, PlayniteMcp.ListenAddress.UrlAclCommands(PlayniteMcp.ListenAddress.NormalizeList(ListenAddress), Port));

        public string FirewallCommand => PlayniteMcp.ListenAddress.FirewallCommand(PlayniteMcp.ListenAddress.NormalizeList(ListenAddress), Port);

        public string Token
        {
            get => token;
            set => SetValue(ref token, value, nameof(Token), nameof(ClaudeCommand), nameof(ClaudeDesktopConfig), nameof(JsonConfig));
        }

        public string ReadOnlyToken
        {
            get => readOnlyToken;
            set => SetValue(ref readOnlyToken, value);
        }

        public bool AllowModifications
        {
            get => allowModifications;
            set => SetValue(ref allowModifications, value);
        }

        public bool AllowGameControl
        {
            get => allowGameControl;
            set => SetValue(ref allowGameControl, value);
        }

        public bool AllowExtensionActions
        {
            get => allowExtensionActions;
            set => SetValue(ref allowExtensionActions, value);
        }

        public bool AllowExtensionIntegrations
        {
            get => allowExtensionIntegrations;
            set => SetValue(ref allowExtensionIntegrations, value);
        }

        public string DefaultSteamLibrary
        {
            get => defaultSteamLibrary;
            set => SetValue(ref defaultSteamLibrary, value);
        }

        public int MaxChangesPerHour
        {
            get => maxChangesPerHour;
            set => SetValue(ref maxChangesPerHour, value);
        }

        public string Status => plugin.ServerStatus;

        public string Endpoint => PlayniteMcp.ListenAddress.Endpoint(ListenAddress, Port);

        public string ClaudeCommand =>
            $"claude mcp add --transport http --scope user playnite {Endpoint} --header \"Authorization: Bearer {Token}\"";

        public string JsonConfig => new JObject
        {
            ["mcpServers"] = new JObject
            {
                ["playnite"] = new JObject
                {
                    ["url"] = Endpoint,
                    ["headers"] = new JObject { ["Authorization"] = "Bearer " + Token }
                }
            }
        }.ToString(Formatting.Indented);

        // Claude Desktop only launches stdio servers from its config; mcp-remote bridges to HTTP.
        // mcp-remote expands ${AUTH_HEADER} itself; no space after the colon avoids Windows argument quoting issues.
        public string ClaudeDesktopConfig => new JObject
        {
            ["mcpServers"] = new JObject
            {
                ["playnite"] = new JObject
                {
                    ["command"] = "npx",
                    ["args"] = new JArray("-y", "mcp-remote", Endpoint, "--header", "Authorization:${AUTH_HEADER}"),
                    ["env"] = new JObject { ["AUTH_HEADER"] = "Bearer " + Token }
                }
            }
        }.ToString(Formatting.Indented);

        public RelayCommand CopyTokenCommand { get; }
        public RelayCommand CopyClaudeCommandCommand { get; }
        public RelayCommand CopyClaudeDesktopConfigCommand { get; }
        public RelayCommand CopyJsonConfigCommand { get; }
        public RelayCommand CopyUrlAclCommand { get; }
        public RelayCommand CopyFirewallCommand { get; }
        public RelayCommand RegenerateTokenCommand { get; }
        public RelayCommand CopyReadOnlyTokenCommand { get; }
        public RelayCommand RegenerateReadOnlyTokenCommand { get; }

        public void BeginEdit()
        {
            Load(plugin.Settings);
            OnPropertyChanged(nameof(Status));
        }

        public void CancelEdit()
        {
            Load(plugin.Settings);
        }

        public void EndEdit()
        {
            var settings = plugin.Settings.Clone();
            settings.Enabled = Enabled;
            settings.Port = Port;
            settings.ListenAddress = PlayniteMcp.ListenAddress.NormalizeList(ListenAddress) ?? PlayniteMcp.ListenAddress.Local;
            settings.AllowRemoteFullAccess = AllowRemoteFullAccess;
            settings.Token = Token;
            settings.ReadOnlyToken = ReadOnlyToken;
            settings.AllowModifications = AllowModifications;
            settings.AllowGameControl = AllowGameControl;
            settings.AllowExtensionActions = AllowExtensionActions;
            settings.AllowExtensionIntegrations = AllowExtensionIntegrations;
            settings.DefaultSteamLibrary = string.IsNullOrWhiteSpace(DefaultSteamLibrary) ? null : DefaultSteamLibrary.Trim();
            settings.MaxChangesPerHour = MaxChangesPerHour;
            plugin.ApplySettings(settings);
        }

        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();
            if (Port < 1024 || Port > 65535)
            {
                errors.Add("Port must be between 1024 and 65535.");
            }

            if (PlayniteMcp.ListenAddress.NormalizeList(ListenAddress) == null)
            {
                errors.Add("Listen addresses must be IPv4 addresses of this PC (e.g. its Tailscale address), separated by commas, or * for every network interface. 127.0.0.1 is always included.");
            }

            if (string.IsNullOrWhiteSpace(Token))
            {
                errors.Add("Access token must not be empty.");
            }

            if (MaxChangesPerHour < 0 || MaxChangesPerHour > 100000)
            {
                errors.Add("Changes per hour must be between 0 (no limit) and 100000.");
            }

            if (string.IsNullOrWhiteSpace(ReadOnlyToken))
            {
                errors.Add("Read-only access token must not be empty.");
            }
            else if (string.Equals(ReadOnlyToken?.Trim(), Token?.Trim(), StringComparison.Ordinal))
            {
                errors.Add("The read-only token must differ from the full-access token.");
            }

            if (!string.IsNullOrWhiteSpace(DefaultSteamLibrary) && !Tools.GameControlTool.IsLibraryReference(DefaultSteamLibrary))
            {
                errors.Add("Default Steam library must be a drive letter (E) or a full folder path (E:\\SteamLibrary).");
            }

            return errors.Count == 0;
        }

        private void Load(McpSettings settings)
        {
            Enabled = settings.Enabled;
            Port = settings.Port;
            ListenAddress = settings.ListenAddress;
            AllowRemoteFullAccess = settings.AllowRemoteFullAccess;
            Token = settings.Token;
            ReadOnlyToken = settings.ReadOnlyToken;
            AllowModifications = settings.AllowModifications;
            AllowGameControl = settings.AllowGameControl;
            AllowExtensionActions = settings.AllowExtensionActions;
            AllowExtensionIntegrations = settings.AllowExtensionIntegrations;
            DefaultSteamLibrary = settings.DefaultSteamLibrary;
            MaxChangesPerHour = settings.MaxChangesPerHour;
        }

        private static void Copy(string text)
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Clipboard can be briefly locked by another app; the text is still selectable in the box.
            }
        }
    }
}
