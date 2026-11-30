using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using I1rr.UnityMcp.Shared;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace I1rr.UnityMcp.Editor
{
    internal static class CodexConnectionSetup
    {
        private const string Server = "i1rr-unity-mcp";
        private const string Official = "unity";
        private const string Config = ".codex/config.toml";

        internal enum Action { Connect, Switch, Restore }

        internal sealed class Result
        {
            public string Message;
            public bool CanSwitch;
            public bool CanRestore;
            public bool Failed;
        }

        internal static string SwitchBackup(string project) => Path.Combine(project, "Library", "i1rr-codex-switch.json");

        // Run on a worker. The Editor must keep dispatching while the real client calls back.
        internal static async Task<Result> Apply(string project, string endpoint, bool authentication, Action action)
        {
            string path = Path.Combine(project, Config);
            string backup = SwitchBackup(project);
            try
            {
                if (McpPathValidator.ContainsSymlink(path) || McpPathValidator.ContainsSymlink(backup))
                    throw new InvalidOperationException("Use a local project configuration without links.");
                string original = File.Exists(path) ? File.ReadAllText(path) : null;
                if (action == Action.Restore)
                {
                    var saved = JObject.Parse(File.ReadAllText(backup));
                    if (original != (string)saved["after"])
                        throw new InvalidOperationException("Codex configuration changed since the switch. Restore the Unity entry from Codex settings.");
                    Write(path, (string)saved["before"]);
                    File.Delete(backup);
                    return new Result { Message = "Restored the previous project configuration. Refresh MCP in existing Codex chats." };
                }
                if (authentication && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UNITY_MCP_TOKEN")))
                    throw new InvalidOperationException("Launch Unity and Codex with UNITY_MCP_TOKEN set to use this project's required authentication.");

                string executable = await FindCodex();
                JObject previous;
                using (var client = new CodexClient(executable, project)) previous = await client.ReadConfig(project);
                bool officialEnabled = IsOfficialEnabled(previous, project);
                if (action == Action.Switch && (!officialEnabled || File.Exists(backup)))
                    throw new InvalidOperationException("A single enabled official Unity MCP entry is required to switch this project.");

                string updated = original ?? "";
                if (action == Action.Connect)
                {
                    var existing = previous["mcp_servers"]?[Server];
                    if (existing?["command"] != null || (existing?["url"] != null && !IsLocalEditorUrl((string)existing["url"])))
                        throw new InvalidOperationException("The i1rr-unity-mcp entry is used by a different server. Review it in Codex before connecting.");
                    updated = SetValue(updated, "features", "mcp_2026_07_28", "true");
                    updated = SetValue(updated, "mcp_servers." + Server, "url", JsonConvert.ToString(endpoint));
                    updated = SetValue(updated, "mcp_servers." + Server, "enabled", "true");
                    if (authentication) updated = SetValue(updated, "mcp_servers." + Server, "bearer_token_env_var", "\"UNITY_MCP_TOKEN\"");
                }
                else
                {
                    // Verify the old path before switching. This also guards against a dropped or untrusted project layer.
                    await Verify(executable, project, endpoint, authentication, false);
                    updated = SetValue(updated, "mcp_servers." + Official, "enabled", "false");
                }

                await KeepOutOfGit(project);
                if (action == Action.Switch)
                    Write(backup, new JObject { ["before"] = original, ["after"] = updated }.ToString(Formatting.None));
                try
                {
                    if (updated != original) Write(path, updated);
                    var observed = await Verify(executable, project, endpoint, authentication, action == Action.Switch);
                    return new Result
                    {
                        Message = action == Action.Switch ? "Verified i1rr in Codex and disabled Unity's MCP for this project. Refresh existing chats." :
                            "Codex verified the current Unity Editor. Refresh MCP in existing chats.",
                        CanSwitch = action == Action.Connect && !File.Exists(backup) && IsOfficialEnabled(observed, project),
                        CanRestore = File.Exists(backup)
                    };
                }
                catch
                {
                    // Leave a concurrently edited configuration and its recovery copy intact.
                    if (updated != original && File.Exists(path) && File.ReadAllText(path) == updated) Write(path, original);
                    if (action == Action.Switch && File.Exists(backup) && (File.Exists(path) ? File.ReadAllText(path) : null) == original)
                        File.Delete(backup);
                    throw;
                }
            }
            catch (Exception ex)
            {
                return new Result { Failed = true, Message = ex.Message, CanRestore = File.Exists(backup) };
            }
        }

        private static async Task<JObject> Verify(string exe, string project, string endpoint, bool auth, bool switched)
        {
            using var client = new CodexClient(exe, project);
            var config = await client.ReadConfig(project);
            var own = config["mcp_servers"]?[Server];
            if ((string)own?["url"] != endpoint || (bool?)own?["enabled"] == false ||
                (bool?)config["features"]?["mcp_2026_07_28"] != true || (auth && (string)own?["bearer_token_env_var"] != "UNITY_MCP_TOKEN"))
                throw new InvalidOperationException("Codex did not load the project settings. Trust this folder in Codex and use a client that supports MCP 2026-07-28.");
            if (switched && (bool?)config["mcp_servers"]?[Official]?["enabled"] != false)
                throw new InvalidOperationException("Codex did not apply the project-local Unity MCP disable.");

            var overrides = new JObject();
            if (config["mcp_servers"] is JObject servers)
                foreach (var server in servers.Properties().Where(p => p.Name != Server))
                    overrides[server.Name] = new JObject { ["enabled"] = false };
            var thread = await client.Call("thread/start", new JObject {
                ["cwd"] = project, ["ephemeral"] = true, ["approvalPolicy"] = "never", ["sandbox"] = "read-only",
                ["config"] = new JObject { ["mcp_servers"] = overrides }
            });
            var reply = await client.Call("mcpServer/tool/call", new JObject {
                ["threadId"] = thread["thread"]["id"], ["server"] = Server, ["tool"] = "get_editor_state", ["arguments"] = new JObject()
            });
            string state = (string)(reply["content"] as JArray)?.FirstOrDefault(x => (string)x["type"] == "text")?["text"];
            if ((bool?)reply["isError"] == true || string.IsNullOrEmpty(state) ||
                !PathEquals((string)JObject.Parse(state)["projectPath"], project))
                throw new InvalidOperationException("Codex did not get Editor state from this Unity project.");
            return config;
        }

        private static bool IsOfficialEnabled(JObject config, string project)
        {
            var entry = config["mcp_servers"]?[Official];
            if (entry?["command"]?.Type != JTokenType.String || (bool?)entry["enabled"] == false ||
                ((string)entry["environment_id"] is string environment && environment != "local")) return false;
            string command = Path.GetFileNameWithoutExtension((string)entry["command"]);
            if (!string.Equals(command, "unity", StringComparison.OrdinalIgnoreCase) || entry["args"] is not JArray args || (string)args.First != "mcp")
                return false;
            for (int i = 1; i < args.Count; i++)
            {
                string argument = (string)args[i] ?? "";
                var parts = argument.Split(new[] { '=' }, 2);
                if (parts[0] is "--runtime" or "--runtime-path" or "--instance" or "--pid" or "--port") return false;
                if (parts[0] != "--project-path") continue;
                string target = parts.Length == 2 ? parts[1] : ++i < args.Count ? (string)args[i] : null;
                if (string.IsNullOrEmpty(target) || !Path.IsPathRooted(target) || !PathEquals(target, project)) return false;
            }
            return true;
        }

        private static bool IsLocalEditorUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme == "http" && uri.Host == "127.0.0.1" && uri.AbsolutePath == "/mcp";

        private static bool PathEquals(string first, string second) => !string.IsNullOrEmpty(first) &&
            string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), Path.DirectorySeparatorChar == '\\' ?
                StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        internal static string SetValue(string text, string table, string key, string value)
        {
            // Only edit ordinary TOML tables and single-line values. Codex validates the effective config after writing.
            if (text.Contains("\"\"\"") || text.Contains("'''"))
                throw new InvalidOperationException("Use the client guide to update a project TOML file containing multiline strings.");
            string newline = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).ToList();
            int start = lines.FindIndex(l => l.Split('#')[0].Trim() == "[" + table + "]");
            if (start < 0)
            {
                if (lines.Count > 0 && lines[lines.Count - 1].Length != 0) lines.Add("");
                lines.Add("[" + table + "]");
                lines.Add(key + " = " + value);
                lines.Add("");
            }
            else
            {
                int end = lines.FindIndex(start + 1, l => l.TrimStart().StartsWith("[", StringComparison.Ordinal));
                if (end < 0) end = lines.Count;
                int entry = lines.FindIndex(start + 1, end - start - 1, l => Regex.IsMatch(l, @"^\s*" + Regex.Escape(key) + @"\s*="));
                if (entry < 0) lines.Insert(start + 1, key + " = " + value);
                else lines[entry] = key + " = " + value;
            }
            return string.Join(newline, lines);
        }

        private static void Write(string path, string text)
        {
            if (text == null) { File.Delete(path); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, text);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static async Task KeepOutOfGit(string project)
        {
            var directory = new DirectoryInfo(project);
            while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, ".git")) &&
                   !File.Exists(Path.Combine(directory.FullName, ".git"))) directory = directory.Parent;
            if (directory == null) return;
            var tracked = await Output("git", "ls-files -- " + Config, project);
            if (tracked.Length != 0) throw new InvalidOperationException("The project Codex config is tracked. Use Codex settings for local connection changes.");
            var ignored = await Output("git", "check-ignore -- " + Config, project, true);
            if (ignored.Length != 0) return;
            var exclude = await Output("git", "rev-parse --path-format=absolute --git-path info/exclude", project);
            var prefix = await Output("git", "rev-parse --show-prefix", project);
            var pattern = Regex.Replace(prefix, @"[\\\[\]*?!# ]", m => "\\" + m.Value);
            if (!Path.IsPathRooted(exclude) || McpPathValidator.ContainsSymlink(exclude))
                throw new InvalidOperationException("Could not locate a local Git exclude file for the client configuration.");
            Directory.CreateDirectory(Path.GetDirectoryName(exclude));
            File.AppendAllText(exclude, "\n/" + pattern + Config + "\n");
        }

        private static async Task<string> FindCodex()
        {
            if (Path.DirectorySeparatorChar == '\\')
            {
                try
                {
                    string installation = await Output("powershell.exe", "-NoProfile -NonInteractive -Command \"(Get-AppxPackage OpenAI.Codex).InstallLocation\"", null);
                    if (Path.IsPathRooted(installation))
                    {
                        var exe = Path.Combine(installation, "app", "resources", "codex.exe");
                        if (File.Exists(exe)) return exe;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { }
            }
            return "codex";
        }

        private static async Task<string> Output(string file, string arguments, string directory, bool allowMissing = false)
        {
            using var process = Process.Start(StartInfo(file, arguments, directory, false));
            try
            {
                var output = await Within(process.StandardOutput.ReadToEndAsync());
                if (!process.WaitForExit(1000) || (process.ExitCode != 0 && !(allowMissing && process.ExitCode == 1)))
                    throw new InvalidOperationException(file + " could not inspect the local configuration.");
                return output.TrimEnd('\r', '\n');
            }
            finally { if (!process.HasExited) process.Kill(); }
        }

        private static ProcessStartInfo StartInfo(string file, string arguments, string directory, bool input) => new ProcessStartInfo(file, arguments) {
            WorkingDirectory = directory ?? "", UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = input, RedirectStandardOutput = true
        };

        private static async Task<T> Within<T>(Task<T> operation)
        {
            if (await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(25))) != operation)
                throw new TimeoutException("Timed out checking Codex. Make sure the Editor is responding and retry.");
            return await operation;
        }

        private sealed class CodexClient : IDisposable
        {
            private readonly Process _process;
            private int _id;

            internal CodexClient(string exe, string project)
            {
                var start = StartInfo(exe, "app-server --stdio", project, true);
                start.RedirectStandardError = true;
                _process = Process.Start(start);
                _process.BeginErrorReadLine();
            }

            internal async Task<JObject> ReadConfig(string project)
            {
                await Call("initialize", new JObject {
                    ["clientInfo"] = new JObject { ["name"] = "i1rr-unity-mcp-setup", ["version"] = McpProtocol.ServerVersion },
                    ["capabilities"] = new JObject { ["experimentalApi"] = true }
                });
                await Send(new JObject { ["method"] = "initialized", ["params"] = new JObject() });
                var result = await Call("config/read", new JObject { ["cwd"] = project });
                return (JObject)result["config"];
            }

            internal async Task<JObject> Call(string method, JObject parameters)
            {
                int id = ++_id;
                await Send(new JObject { ["id"] = id, ["method"] = method, ["params"] = parameters });
                while (true)
                {
                    string line = await Within(_process.StandardOutput.ReadLineAsync());
                    if (line == null) throw new InvalidOperationException("Codex closed before completing the setup check.");
                    var message = JObject.Parse(line);
                    if (message["id"]?.Type != JTokenType.Integer || (int)message["id"] != id) continue;
                    if (message["error"] != null)
                        throw new InvalidOperationException("Codex could not complete " + method + ". Check that the running Codex version supports stateless MCP.");
                    return (JObject)message["result"];
                }
            }

            private async Task Send(JObject message)
            {
                await _process.StandardInput.WriteLineAsync(message.ToString(Formatting.None));
                await _process.StandardInput.FlushAsync();
            }

            public void Dispose()
            {
                try { if (!_process.HasExited) _process.Kill(); }
                catch (InvalidOperationException) { }
                finally { _process.Dispose(); }
            }
        }
    }
}
