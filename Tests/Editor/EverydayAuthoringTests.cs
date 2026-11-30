using System;
using System.IO;
using I1rr.UnityMcp.Shared;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace I1rr.UnityMcp.Editor.Tests
{
    public sealed class EverydayAuthoringTests
    {
        private string _folder;
        private string _originalRoot;

        [SetUp]
        public void SetUp()
        {
            string name = "__McpAuthoring_" + Guid.NewGuid().ToString("N");
            _folder = "Assets/" + name;
            AssetDatabase.CreateFolder("Assets", name);
            _originalRoot = McpPathValidator.ProjectRoot;
            McpPathValidator.ProjectRoot = Path.GetDirectoryName(Application.dataPath);
        }

        [TearDown]
        public void TearDown()
        {
            AssetDatabase.DeleteAsset(_folder);
            if (!string.IsNullOrEmpty(_originalRoot)) McpPathValidator.ProjectRoot = _originalRoot;
        }

        [Test]
        public void SerializedAssetPreviewSaveReloadAndUndo()
        {
            var asset = ScriptableObject.CreateInstance<McpAuthoringFixture>();
            asset.value = 17;
            string path = _folder + "/Config.asset";
            AssetDatabase.CreateAsset(asset, path);
            var args = new JObject { ["path"] = path, ["property_path"] = "value", ["value"] = 29, ["dry_run"] = true };
            var preview = EverydayAssetTools.SetSerializedAssetField(args);
            Assert.That((int?)preview["value"], Is.EqualTo(29), preview.ToString());
            Assert.That(asset.value, Is.EqualTo(17));

            args["dry_run"] = false;
            Undo.IncrementCurrentGroup();
            var saved = EverydayAssetTools.SetSerializedAssetField(args);
            Assert.That((string)saved["status"], Is.EqualTo("saved"), saved.ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            Assert.That(AssetDatabase.LoadAssetAtPath<McpAuthoringFixture>(path).value, Is.EqualTo(29));
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.That(asset.value, Is.EqualTo(17));
        }

        [Test]
        public void LinkedPrefabAndSceneEditsPreviewWithoutEffectsAndUndoTogether()
        {
            var scene = SceneManager.GetActiveScene();
            int rootCount = scene.rootCount;
            var parent = new GameObject("Parent");
            GameObject instance = null;
            try
            {
                string path = _folder + "/Target.prefab";
                var original = new GameObject("Crate");
                try { PrefabUtility.SaveAsPrefabAsset(original, path); }
                finally { Object.DestroyImmediate(original); }
                var args = new JObject { ["path"] = path, ["dry_run"] = true };
                Assert.That((string)EverydaySceneTools.InstantiatePrefab(args)["status"], Is.EqualTo("preview"));
                Assert.That(scene.rootCount, Is.EqualTo(rootCount + 1));
                args["dry_run"] = false;
                var made = EverydaySceneTools.InstantiatePrefab(args);
                Assert.That((string)made["status"], Is.EqualTo("created"), made.ToString());
                instance = Array.Find(scene.GetRootGameObjects(), item => item.GetMcpId().ToString() == (string)made["instance_id_exact"]);
                Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance), Is.EqualTo(path));
                string originalName = instance.name;
                var edit = new JObject { ["instanceId"] = made["instance_id_exact"], ["name"] = "Renamed", ["parent_instance_id"] = parent.GetMcpId(), ["dry_run"] = true };
                Assert.That((string)EverydaySceneTools.EditGameObject(edit)["status"], Is.EqualTo("preview"));
                Assert.That(instance.transform.parent, Is.Null);
                edit["dry_run"] = false;
                var changed = EverydaySceneTools.EditGameObject(edit);
                Assert.That((string)changed["status"], Is.EqualTo("changed"), changed.ToString());
                Assert.That(instance.transform.parent, Is.EqualTo(parent.transform));
                Assert.That(instance.name, Is.EqualTo("Renamed"));
                Undo.FlushUndoRecordObjects();
                Undo.PerformUndo();
                Assert.That(instance.transform.parent, Is.Null);
                Assert.That(instance.name, Is.EqualTo(originalName));
            }
            finally
            {
                if (instance != null) Object.DestroyImmediate(instance);
                Object.DestroyImmediate(parent);
            }
        }

        [Test]
        public void TextureImporterRejectsInvalidFieldsBeforeSavingAndKeepsPlatformOverrides()
        {
            string path = _folder + "/Icon.png";
            var texture = new Texture2D(16, 16);
            try { File.WriteAllBytes(path, texture.EncodeToPNG()); }
            finally { Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            var platform = importer.GetPlatformTextureSettings("Standalone");
            platform.overridden = true;
            platform.maxTextureSize = 128;
            importer.SetPlatformTextureSettings(platform);
            importer.SaveAndReimport();
            var change = new JObject { ["max_size"] = 256, ["unknown"] = true };
            var args = new JObject { ["path"] = path, ["settings"] = change };
            Assert.That((string)EverydayAssetTools.SetTextureImportSettings(args)["error_code"], Is.EqualTo(McpErrorCodes.InvalidParameter));
            Assert.That(importer.maxTextureSize, Is.Not.EqualTo(256));
            change.Remove("unknown");
            args["dry_run"] = true;
            Assert.That((int?)EverydayAssetTools.SetTextureImportSettings(args)["settings"]["max_size"], Is.EqualTo(256));
            Assert.That(importer.maxTextureSize, Is.Not.EqualTo(256));
            args["dry_run"] = false;
            var applied = EverydayAssetTools.SetTextureImportSettings(args);
            Assert.That((string)applied["status"], Is.EqualTo("reimported"), applied.ToString());
            importer = (TextureImporter)AssetImporter.GetAtPath(path);
            Assert.That(importer.maxTextureSize, Is.EqualTo(256));
            Assert.That(importer.GetPlatformTextureSettings("Standalone").maxTextureSize, Is.EqualTo(128));
        }
    }
}
