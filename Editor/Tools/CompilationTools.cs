using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using I1rr.UnityMcp.Shared;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;

namespace I1rr.UnityMcp.Editor
{
    [McpToolCategory("Editor")]
    public static class CompilationTools
    {
        private const int DiagnosticScanLimit = 500;
        private static readonly Regex CompilerDiagnostic = new Regex(
            @"\b(error|warning)\s+[A-Za-z][A-Za-z0-9]*\d+\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        #region get_compilation_errors

        [McpTool("get_compilation_errors",
            "Snapshot compiler and analyzer diagnostics from recent Console entries, cached compilation events, and buffered warnings and errors hidden by the Console filters. Coverage metadata describes this bounded snapshot; request and verify a fresh compile for clean-compiler proof.",
            InputSchemaJson = @"{
                ""type"": ""object"",
                ""properties"": {}
            }")]
        public static JObject GetCompilationErrors(JObject parameters)
        {
            return BuildCompilationDiagnostics();
        }

        [McpTool("refresh_and_get_compilation_errors",
            "Request an asset refresh and return a diagnostics snapshot. This does not wait for compilation or domain reload; poll editor state and verify loaded code.",
            InputSchemaJson = @"{
                ""type"": ""object"",
                ""properties"": {
                    ""request_id"": { ""type"": ""string"", ""description"": ""Optional refresh UUID for safe retry and status lookup."" },
                    ""forceSynchronousImport"": {
                        ""type"": ""boolean"",
                        ""description"": ""If true, use ForceSynchronousImport to reduce race conditions in automation loops. Default true.""
                    },
                    ""settleMs"": {
                        ""type"": ""integer"",
                        ""minimum"": 0,
                        ""maximum"": 5000,
                        ""description"": ""Deprecated and ignored: sleeping on the Unity main thread cannot settle compilation. Always returns immediately after refresh.""
                    }
                }
            }")]
        public static JObject RefreshAndGetCompilationErrors(JObject parameters)
        {
            var forceSynchronousImport = parameters["forceSynchronousImport"]?.Value<bool?>() ?? true;

            var options = forceSynchronousImport
                ? ImportAssetOptions.ForceSynchronousImport
                : ImportAssetOptions.Default;

            var request = RefreshRequests.Request(parameters, options);
            if (request["error"] != null || request["error_code"] != null) return request;

            // Compilation/reload needs subsequent Editor ticks. Never sleep here.
            var diagnostics = BuildCompilationDiagnostics();
            diagnostics.Merge(request);
            diagnostics["force_synchronous_import"] = forceSynchronousImport;
            diagnostics["settle_ms"] = 0;
            return diagnostics;
        }

        private static JObject BuildCompilationDiagnostics()
        {
            var messages = new List<JObject>();
            int consoleCount = 0, consoleScanned = 0;
            bool consoleAvailable = false;
            string source = "console";

            // Primary source: EditorUtility-based compilation messages via LogEntries reflection
            try
            {
                var logEntriesType = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.LogEntries");
                if (logEntriesType != null)
                {
                    var startGetting = logEntriesType.GetMethod("StartGettingEntries", BindingFlags.Static | BindingFlags.Public);
                    var endGetting = logEntriesType.GetMethod("EndGettingEntries", BindingFlags.Static | BindingFlags.Public);
                    var getEntry = logEntriesType.GetMethod("GetEntryInternal", BindingFlags.Static | BindingFlags.Public);
                    var logEntryType = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.LogEntry");

                    if (startGetting != null && endGetting != null && getEntry != null && logEntryType != null)
                    {
                        consoleCount = (int)startGetting.Invoke(null, null);
                        try
                        {
                            consoleAvailable = true;
                            var messageField = logEntryType.GetField("message");
                            var fileField = logEntryType.GetField("file");
                            var lineField = logEntryType.GetField("line");
                            // Recent diagnostics must not disappear behind older gameplay logs.
                            for (int i = Math.Max(0, consoleCount - DiagnosticScanLimit); i < consoleCount; i++)
                            {
                                var entry = Activator.CreateInstance(logEntryType);
                                if (getEntry.Invoke(null, new[] { (object)i, entry }) is false) continue;
                                consoleScanned++;

                                var message = (string)messageField?.GetValue(entry);
                                var file = (string)fileField?.GetValue(entry);
                                var line = (int)(lineField?.GetValue(entry) ?? 0);
                                var diagnostic = ParseDiagnostic(message, file, line);
                                if (diagnostic != null) messages.Add(diagnostic);
                            }
                        }
                        finally
                        {
                            endGetting.Invoke(null, null);
                        }
                    }
                }
            }
            catch
            {
                // Unity can change the native Console API. The managed sources below still work.
            }

            // If reflection approach yielded nothing, try the CompilationPipeline events cache
            if (messages.Count == 0)
            {
                source = "compilation_event_cache";
                messages.AddRange(CompilationMessageCache.GetMessages());
            }

            // The native rows follow the Console's search and severity filters. The
            // log callback still receives hidden rows. Prefer native or cached details
            // when the same diagnostic is already present with a file or call stack.
            int priorCount = messages.Count;
            var seen = new HashSet<string>(messages.Select(message => FirstLine((string)message["message"])), StringComparer.Ordinal);
            foreach (var message in ConsoleTools.GetRecentWarningAndErrorMessages(DiagnosticScanLimit))
            {
                var diagnostic = ParseDiagnostic(message);
                if (diagnostic != null && seen.Add(FirstLine(message))) messages.Add(diagnostic);
            }
            if (messages.Count > priorCount) source = priorCount == 0 ? "console_buffer" : source + "+console_buffer";

            int errorCount = messages.Count(m => m["type"]?.Value<string>() == "error");
            int warningCount = messages.Count(m => m["type"]?.Value<string>() == "warning");

            return new JObject
            {
                ["errors"] = errorCount,
                ["warnings"] = warningCount,
                ["messages"] = new JArray(messages),
                ["is_compiling"] = EditorApplication.isCompiling,
                ["is_updating"] = EditorApplication.isUpdating,
                ["snapshot_only"] = true,
                ["source"] = source,
                ["console_snapshot_available"] = consoleAvailable,
                ["console_entries_available"] = consoleCount,
                ["console_entries_scanned"] = consoleScanned,
                ["console_scan_truncated"] = consoleCount > consoleScanned,
                ["editor_state"] = EditorControlTools.GetEditorState(new JObject())
            };
        }

        private static JObject ParseDiagnostic(string message, string file = null, int line = 0)
        {
            if (string.IsNullOrEmpty(message)) return null;
            var match = CompilerDiagnostic.Match(message);
            if (!match.Success) return null;
            return new JObject
            {
                ["type"] = match.Groups[1].Value.ToLowerInvariant(), ["message"] = message.Trim(),
                ["file"] = file ?? "", ["line"] = line
            };
        }

        private static string FirstLine(string message)
        {
            if (message == null) return "";
            int newline = message.IndexOf('\n');
            return (newline < 0 ? message : message.Substring(0, newline)).Trim();
        }

        #endregion

        #region get_asmdef_info

        [McpTool("get_asmdef_info",
            "Get Assembly Definition (.asmdef) information: references, platforms, defines, and settings.",
            InputSchemaJson = @"{
                ""type"": ""object"",
                ""properties"": {
                    ""path"": { ""type"": ""string"", ""description"": ""Project-relative path to the .asmdef file."" },
                    ""name"": { ""type"": ""string"", ""description"": ""Assembly definition name (will search for it if path not provided)."" }
                }
            }")]
        public static JObject GetAsmdefInfo(JObject parameters)
        {
            var inputPath = parameters["path"]?.Value<string>();
            var name = parameters["name"]?.Value<string>();

            if (string.IsNullOrWhiteSpace(inputPath) && string.IsNullOrWhiteSpace(name))
                return Error("Either 'path' or 'name' must be provided.");

            string resolvedPath = null;

            if (!string.IsNullOrWhiteSpace(inputPath))
            {
                var validation = McpPathValidator.ValidatePath(inputPath);
                if (!validation.IsValid)
                    return Error(validation.Error);
                resolvedPath = validation.ResolvedPath;
            }
            else
            {
                // Search for asmdef by name
                var guids = AssetDatabase.FindAssets($"t:asmdef {name}");
                foreach (var guid in guids)
                {
                    var assetPath = AssetDatabase.GUIDToAssetPath(guid);
                    var asmdefContent = File.ReadAllText(assetPath);
                    try
                    {
                        var parsed = JObject.Parse(asmdefContent);
                        if (string.Equals(parsed["name"]?.Value<string>(), name, StringComparison.OrdinalIgnoreCase))
                        {
                            resolvedPath = Path.GetFullPath(assetPath);
                            break;
                        }
                    }
                    catch
                    {
                        // Skip malformed files
                    }
                }

                if (resolvedPath == null)
                    return Error($"Assembly definition '{name}' not found.");
            }

            if (!File.Exists(resolvedPath))
                return Error($"File not found: {inputPath ?? name}");

            string content;
            try
            {
                content = File.ReadAllText(resolvedPath);
            }
            catch (Exception ex)
            {
                return Error($"Failed to read file: {ex.Message}");
            }

            JObject asmdef;
            try
            {
                asmdef = JObject.Parse(content);
            }
            catch (Exception ex)
            {
                return Error($"Failed to parse asmdef JSON: {ex.Message}");
            }

            var result = new JObject
            {
                ["name"] = asmdef["name"]?.Value<string>(),
                ["path"] = GetProjectRelativePath(resolvedPath),
                ["rootNamespace"] = asmdef["rootNamespace"]?.Value<string>() ?? "",
                ["references"] = asmdef["references"] ?? new JArray(),
                ["includePlatforms"] = asmdef["includePlatforms"] ?? new JArray(),
                ["excludePlatforms"] = asmdef["excludePlatforms"] ?? new JArray(),
                ["defineConstraints"] = asmdef["defineConstraints"] ?? new JArray(),
                ["versionDefines"] = asmdef["versionDefines"] ?? new JArray(),
                ["allowUnsafeCode"] = asmdef["allowUnsafeCode"]?.Value<bool>() ?? false,
                ["autoReferenced"] = asmdef["autoReferenced"]?.Value<bool>() ?? true,
                ["overrideReferences"] = asmdef["overrideReferences"]?.Value<bool>() ?? false,
                ["precompiledReferences"] = asmdef["precompiledReferences"] ?? new JArray(),
                ["noEngineReferences"] = asmdef["noEngineReferences"]?.Value<bool>() ?? false
            };

            return result;
        }

        #endregion

        #region Helpers

        private static string GetProjectRelativePath(string absolutePath)
        {
            var root = McpPathValidator.ProjectRoot;
            if (absolutePath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return absolutePath.Substring(root.Length).Replace('\\', '/');
            return absolutePath.Replace('\\', '/');
        }

        private static JObject Error(string message)
        {
            return McpError.Create(McpErrorCodes.InternalError, message);
        }

        #endregion

        #region CompilationMessageCache

        /// <summary>
        /// Caches compilation messages from CompilationPipeline events.
        /// </summary>
        private static class CompilationMessageCache
        {
            private static readonly object CacheLock = new();
            private static readonly List<JObject> Messages = new();

            [InitializeOnLoadMethod]
            private static void Initialize()
            {
                CompilationPipeline.assemblyCompilationFinished -= OnAssemblyCompilationFinished;
                CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompilationFinished;
                CompilationPipeline.compilationStarted -= OnCompilationStarted;
                CompilationPipeline.compilationStarted += OnCompilationStarted;
            }

            private static void OnCompilationStarted(object context)
            {
                lock (CacheLock)
                {
                    Messages.Clear();
                }
            }

            private static void OnAssemblyCompilationFinished(string assemblyPath, CompilerMessage[] messages)
            {
                lock (CacheLock)
                {
                    foreach (var msg in messages)
                    {
                        if (msg.type == CompilerMessageType.Error || msg.type == CompilerMessageType.Warning)
                        {
                            Messages.Add(new JObject
                            {
                                ["type"] = msg.type == CompilerMessageType.Error ? "error" : "warning",
                                ["message"] = msg.message,
                                ["file"] = msg.file,
                                ["line"] = msg.line,
                                ["column"] = msg.column,
                                ["assembly"] = Path.GetFileNameWithoutExtension(assemblyPath)
                            });
                        }
                    }
                }
            }

            public static List<JObject> GetMessages()
            {
                lock (CacheLock)
                {
                    return new List<JObject>(Messages);
                }
            }
        }

        #endregion
    }
}
