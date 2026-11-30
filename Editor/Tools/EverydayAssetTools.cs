using System;
using System.Linq;
using I1rr.UnityMcp.Shared;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace I1rr.UnityMcp.Editor
{
    [McpToolCategory("Asset")]
    public static class EverydayAssetTools
    {
        [McpTool("set_serialized_asset_field", "Preview or save a typed field on a ScriptableObject asset under Assets/. Paths and values use the same format as get_serialized_asset and set_component_property. Returns the old and resulting value. Changes support Editor Undo.",
            InputSchemaJson = @"{""type"":""object"",""properties"":{
                ""path"":{""type"":""string"",""description"":""Path to the main ScriptableObject asset under Assets/.""},
                ""property_path"":{""type"":""string"",""description"":""Serialized field path, including nested fields or existing array elements.""},
                ""value"":{""description"":""Value in the serialized property's JSON representation.""},
                ""dry_run"":{""type"":""boolean"",""description"":""Validate and return the old and proposed values without saving.""}},
                ""required"":[""path"",""property_path"",""value""]}")]
        public static JObject SetSerializedAssetField(JObject args)
        {
            if (!TryAssetPath(args, out string path, out var error)) return error;
            if (args["property_path"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)args["property_path"]) || args["value"] == null)
                return Invalid("Supply a serialized property_path and value.");
            if (args["dry_run"] != null && args["dry_run"].Type != JTokenType.Boolean)
                return Invalid("dry_run must be a boolean.");

            string field = (string)args["property_path"];
            bool preview = (bool?)args["dry_run"] ?? false;
            var asset = AssetDatabase.LoadMainAssetAtPath(path) as ScriptableObject;
            if (asset == null) return McpError.Create(McpErrorCodes.NotFound, "No main ScriptableObject asset was found at this path.");
            if (!preview && EditorUtility.IsDirty(asset))
                return McpError.Create(McpErrorCodes.InvalidState, "Save the asset's existing changes before editing it through this tool.");

            using var serialized = new SerializedObject(asset);
            using var property = serialized.FindProperty(field);
            if (property == null || !property.editable || field == "m_Script" || field == "m_Name" || property.propertyType == SerializedPropertyType.ArraySize)
                return Invalid("Select an editable serialized field. Script, asset name and raw array size are excluded.");

            var before = SerializedPropertyReader.ReadProperty(property);
            try
            {
                string problem = ComponentWriteTools.SetPropertyValue(property, args["value"]);
                if (problem != null) return Invalid(problem);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
            {
                return Invalid("The value does not fit the serialized field: " + ex.Message);
            }
            var proposed = SerializedPropertyReader.ReadProperty(property);
            bool changed = serialized.hasModifiedProperties;
            if (!preview && changed)
            {
                if (!AssetDatabase.IsOpenForEdit(path)) return McpError.Create(McpErrorCodes.InvalidState, "The asset is not open for editing.");
                // ApplyModifiedProperties registers Undo for the serialized change.
                serialized.ApplyModifiedProperties();
                AssetDatabase.SaveAssetIfDirty(asset);
                serialized.Update();
                proposed = SerializedPropertyReader.ReadProperty(property);
            }

            return new JObject
            {
                ["path"] = path, ["guid"] = AssetDatabase.AssetPathToGUID(path), ["property_path"] = field,
                ["status"] = preview ? "preview" : changed ? "saved" : "unchanged", ["previous_value"] = before, ["value"] = proposed
            };
        }

        [McpTool("set_texture_import_settings", "Preview or apply selected global settings for a texture or sprite importer. Omitting settings reads current values. Applying saves and reimports only this asset. Supply the returned previous settings to restore it. Platform overrides are kept.",
            InputSchemaJson = @"{""type"":""object"",""properties"":{
                ""path"":{""type"":""string"",""description"":""Texture or sprite source path under Assets/.""},
                ""dry_run"":{""type"":""boolean"",""description"":""Preview the effective global settings without reimporting.""},
                ""settings"":{""type"":""object"",""additionalProperties"":false,""description"":""Only specified global importer fields are changed. Platform overrides are left as authored."",""properties"":{
                    ""max_size"":{""type"":""integer"",""enum"":[32,64,128,256,512,1024,2048,4096,8192,16384]},
                    ""compression"":{""type"":""string"",""enum"":[""Uncompressed"",""CompressedLQ"",""Compressed"",""CompressedHQ""]},
                    ""srgb"":{""type"":""boolean""},""mipmaps"":{""type"":""boolean""},
                    ""filter_mode"":{""type"":""string"",""enum"":[""Point"",""Bilinear"",""Trilinear""]}}}},""required"":[""path""]}")]
        public static JObject SetTextureImportSettings(JObject args)
        {
            if (!TryAssetPath(args, out string path, out var error)) return error;
            if (args["settings"] != null && args["settings"] is not JObject || args["dry_run"] != null && args["dry_run"].Type != JTokenType.Boolean)
                return Invalid("settings must be an object and dry_run must be a boolean.");
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null) return McpError.Create(McpErrorCodes.NotFound, "No TextureImporter was found at this path.");
            bool preview = (bool?)args["dry_run"] ?? false;
            var previous = ImportSettings(importer);
            var proposed = (JObject)previous.DeepClone();
            foreach (var field in ((JObject)args["settings"] ?? new JObject()).Properties())
            {
                bool valid = field.Name switch
                {
                    "max_size" => field.Value.Type == JTokenType.Integer &&
                        new[] { 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384 }.Any(size => JToken.DeepEquals(new JValue(size), field.Value)),
                    "compression" => IsNamedEnum<TextureImporterCompression>(field.Value),
                    "filter_mode" => IsNamedEnum<FilterMode>(field.Value),
                    "srgb" or "mipmaps" => field.Value.Type == JTokenType.Boolean,
                    _ => false
                };
                if (!valid) return Invalid("Unsupported setting or value: " + field.Name);
                proposed[field.Name] = field.Value.DeepClone();
            }
            bool changed = !JToken.DeepEquals(previous, proposed);
            if (!preview && changed)
            {
                if (EditorUtility.IsDirty(importer) || !AssetDatabase.IsOpenForEdit(path))
                    return McpError.Create(McpErrorCodes.InvalidState, "Apply pending changes and make the importer writable before reimporting.");
                if ((int)previous["max_size"] != (int)proposed["max_size"]) importer.maxTextureSize = (int)proposed["max_size"];
                if ((string)previous["compression"] != (string)proposed["compression"]) importer.textureCompression = Enum.Parse<TextureImporterCompression>((string)proposed["compression"]);
                if ((bool)previous["srgb"] != (bool)proposed["srgb"]) importer.sRGBTexture = (bool)proposed["srgb"];
                if ((bool)previous["mipmaps"] != (bool)proposed["mipmaps"]) importer.mipmapEnabled = (bool)proposed["mipmaps"];
                if ((string)previous["filter_mode"] != (string)proposed["filter_mode"]) importer.filterMode = Enum.Parse<FilterMode>((string)proposed["filter_mode"]);
                importer.SaveAndReimport();
                var reimported = AssetImporter.GetAtPath(path) as TextureImporter;
                if (reimported == null) return McpError.Create(McpErrorCodes.InvalidState, "The importer disappeared during reimport. Inspect the asset before retrying.");
                proposed = ImportSettings(reimported);
            }

            return new JObject
            {
                ["path"] = path, ["status"] = preview ? "preview" : changed ? "reimported" : "unchanged",
                ["previous_settings"] = previous, ["settings"] = proposed
            };
        }

        private static JObject ImportSettings(TextureImporter importer) => new JObject
        {
            ["max_size"] = importer.maxTextureSize, ["compression"] = importer.textureCompression.ToString(),
            ["srgb"] = importer.sRGBTexture, ["mipmaps"] = importer.mipmapEnabled, ["filter_mode"] = importer.filterMode.ToString()
        };

        private static bool IsNamedEnum<T>(JToken value) where T : struct, Enum =>
            value.Type == JTokenType.String && Enum.IsDefined(typeof(T), (string)value);

        internal static bool TryAssetPath(JObject args, out string path, out JObject error)
        {
            path = args["path"]?.Type == JTokenType.String ? ((string)args["path"]).Replace('\\', '/') : null;
            if (path == null || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                !McpPathValidator.ValidateAndResolvePath(path, "Assets").IsValid)
            {
                error = Invalid("Use a project asset path under Assets/ without traversal or links.");
                return false;
            }
            error = null;
            return true;
        }

        private static JObject Invalid(string message) => McpError.Create(McpErrorCodes.InvalidParameter, message);
    }
}
