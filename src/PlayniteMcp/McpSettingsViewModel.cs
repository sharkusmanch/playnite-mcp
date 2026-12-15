using System;
using System.Collections.Generic;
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
        private string token;
        private string readOnlyToken;
        private bool allowModifications;
        private bool allowGameControl;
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
            set => SetValue(ref port, value, nameof(Port), nameof(Endpoint), nameof(ClaudeCommand), nameof(ClaudeDesktopConfig), nameof(JsonConfig));
        }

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

        public string Endpoint => $"http://127.0.0.1:{Port}/mcp";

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
            settings.Token = Token;
            settings.ReadOnlyToken = ReadOnlyToken;
            settings.AllowModifications = AllowModifications;
            settings.AllowGameControl = AllowGameControl;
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
            Token = settings.Token;
            ReadOnlyToken = settings.ReadOnlyToken;
            AllowModifications = settings.AllowModifications;
            AllowGameControl = settings.AllowGameControl;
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
