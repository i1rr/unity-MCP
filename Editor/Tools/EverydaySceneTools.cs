#if UNITY_6000_6_OR_NEWER
using ObjectId = System.UInt64;
#else
using ObjectId = System.Int32;
#endif
using System;
using System.Globalization;
using I1rr.UnityMcp.Shared;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace I1rr.UnityMcp.Editor
{
    [McpToolCategory("Scene")]
    public static class EverydaySceneTools
    {
        [McpTool("instantiate_prefab", "Preview or instantiate a linked prefab in the active scene or under a specified parent. Supports Undo. Save the scene separately.",
            InputSchemaJson = @"{""type"":""object"",""properties"":{
                ""path"":{""type"":""string"",""description"":""Prefab asset path under Assets/.""},
                ""parent_instance_id"":{""description"":""Live parent GameObject ID as a decimal string or integer. Omit for the active scene root.""},
                ""dry_run"":{""type"":""boolean"",""description"":""Validate and show the target scene and parent without creating anything.""}},""required"":[""path""]}")]
        public static JObject InstantiatePrefab(JObject args)
        {
            var readiness = CheckEditMode(args);
            if (readiness != null) return readiness;
            if (!EverydayAssetTools.TryAssetPath(args, out string path, out var error)) return error;
            var prefab = AssetDatabase.LoadMainAssetAtPath(path) as GameObject;
            if (prefab == null || !PrefabUtility.IsPartOfPrefabAsset(prefab))
                return McpError.Create(McpErrorCodes.NotFound, "No prefab asset was found at this path.");
            if (!ResolveParent(args["parent_instance_id"], out var parent, out error)) return error;
            var scene = parent != null ? parent.scene : SceneManager.GetActiveScene();
            if (!IsSceneEditable(scene)) return Invalid("Choose a parent in a loaded scene or make a loaded scene active.");

            bool preview = (bool?)args["dry_run"] ?? false;
            var result = new JObject
            {
                ["status"] = preview ? "preview" : "created", ["path"] = path,
                ["scene"] = scene.path, ["parent_instance_id"] = SceneId(parent)
            };
            if (preview) return result;
            Undo.IncrementCurrentGroup();
            var instance = (GameObject)(parent == null ? PrefabUtility.InstantiatePrefab(prefab, scene) :
                PrefabUtility.InstantiatePrefab(prefab, parent.transform));
            if (instance == null) return McpError.Create(McpErrorCodes.InvalidState, "Unity did not instantiate the prefab.");
            Undo.RegisterCreatedObjectUndo(instance, "Instantiate " + prefab.name);
            EditorSceneManager.MarkSceneDirty(instance.scene);
            result["instanceId"] = instance.GetMcpId();
            result["instance_id_exact"] = SceneId(instance);
            result["name"] = instance.name;
            return result;
        }

        [McpTool("edit_gameobject", "Preview or rename and reparent a scene GameObject. Reparenting preserves the world transform where Unity can represent it. Supports a single Undo. Save the scene separately.",
            InputSchemaJson = @"{""type"":""object"",""properties"":{
                ""instanceId"":{""description"":""Live GameObject ID as a decimal string or integer.""},
                ""name"":{""type"":""string"",""description"":""New name. Omit to keep the current name.""},
                ""parent_instance_id"":{""description"":""Live parent ID as a decimal string or integer. Null moves to the scene root. Omit to keep the existing parent.""},
                ""dry_run"":{""type"":""boolean"",""description"":""Show the current and proposed values without modifying the scene.""}},""required"":[""instanceId""]}")]
        public static JObject EditGameObject(JObject args)
        {
            var readiness = CheckEditMode(args);
            if (readiness != null) return readiness;
            var target = ResolveObject(args["instanceId"]);
            if (target == null) return McpError.Create(McpErrorCodes.NotFound, "Select an editable scene GameObject by its live ID.");
            if (args["name"] == null && args["parent_instance_id"] == null)
                return Invalid("Supply name or parent_instance_id.");
            var nameToken = args["name"];
            if (nameToken != null && (nameToken.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)nameToken)))
                return Invalid("name must be a nonblank string.");

            var transform = target.transform;
            var previousParent = transform.parent != null ? transform.parent.gameObject : null;
            var parent = previousParent;
            var parentToken = args["parent_instance_id"];
            if (parentToken != null && !ResolveParent(parentToken, out parent, out var error)) return error;
            if (parent != null && (parent.scene != target.scene || parent == target || parent.transform.IsChildOf(transform)))
                return Invalid("The new parent must be in the same scene and outside the target hierarchy.");
            bool reparent = parent != previousParent;
            if (reparent && PrefabUtility.IsPartOfNonAssetPrefabInstance(target) &&
                !PrefabUtility.IsOutermostPrefabInstanceRoot(target) && !PrefabUtility.IsAddedGameObjectOverride(target))
                return Invalid("Unity does not allow moving this inherited prefab child. Move the instance root or edit the prefab source.");

            string previousName = target.name;
            string name = (string)nameToken ?? previousName;
            bool rename = name != previousName;
            bool preview = (bool?)args["dry_run"] ?? false;
            if (!preview && (rename || reparent))
            {
                Undo.IncrementCurrentGroup();
                int group = Undo.GetCurrentGroup();
                Undo.SetCurrentGroupName("Edit GameObject");
                if (reparent)
                {
                    Undo.SetTransformParent(transform, parent != null ? parent.transform : null, "Reparent GameObject");
                    if (transform.parent != (parent != null ? parent.transform : null))
                        return McpError.Create(McpErrorCodes.InvalidState, "Unity rejected the parent change.");
                }
                if (rename)
                {
                    Undo.RecordObject(target, "Rename GameObject");
                    target.name = name;
                    PrefabUtility.RecordPrefabInstancePropertyModifications(target);
                }
                Undo.CollapseUndoOperations(group);
                EditorSceneManager.MarkSceneDirty(target.scene);
            }

            return new JObject
            {
                ["status"] = preview ? "preview" : rename || reparent ? "changed" : "unchanged",
                ["instance_id_exact"] = SceneId(target), ["previous_name"] = previousName, ["name"] = name,
                ["previous_parent_instance_id"] = SceneId(previousParent), ["parent_instance_id"] = SceneId(parent)
            };
        }

        private static JObject CheckEditMode(JObject args)
        {
            if (args["dry_run"] != null && args["dry_run"].Type != JTokenType.Boolean) return Invalid("dry_run must be a boolean.");
            if (EditorApplication.isPlayingOrWillChangePlaymode || PrefabStageUtility.GetCurrentPrefabStage() != null)
                return McpError.Create(McpErrorCodes.InvalidState, "Use this tool in Edit Mode with a regular scene open.");
            return null;
        }

        private static bool ResolveParent(JToken token, out GameObject parent, out JObject error)
        {
            parent = ResolveObject(token);
            error = token != null && token.Type != JTokenType.Null && parent == null ?
                McpError.Create(McpErrorCodes.NotFound, "Parent must be an editable scene GameObject identified by its live ID.") : null;
            return error == null;
        }

        private static GameObject ResolveObject(JToken token)
        {
            if (token == null || (token.Type != JTokenType.String && token.Type != JTokenType.Integer) ||
                !ObjectId.TryParse((string)token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return null;
            var gameObject = ObjectIdentity.Resolve(id) as GameObject;
            return gameObject != null && !EditorUtility.IsPersistent(gameObject) && IsSceneEditable(gameObject.scene) ? gameObject : null;
        }

        private static bool IsSceneEditable(Scene scene) => scene.IsValid() && scene.isLoaded && !EditorSceneManager.IsPreviewScene(scene);

        private static JToken SceneId(GameObject gameObject) => gameObject == null ? JValue.CreateNull() :
            new JValue(gameObject.GetMcpId().ToString(CultureInfo.InvariantCulture));

        private static JObject Invalid(string message) => McpError.Create(McpErrorCodes.InvalidParameter, message);
    }
}
