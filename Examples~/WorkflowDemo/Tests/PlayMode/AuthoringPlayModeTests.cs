using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace WorkflowDemo.Tests
{
    public sealed class AuthoringPlayModeTests
    {
        [UnityTest]
        public IEnumerator LandingLaneMatchesTarget()
        {
            var config = Resources.Load<WorkflowDemoConfiguration>("WorkflowDemoConfiguration");
            Assert.That(config, Is.Not.Null, "Create the workflow demo scene first.");
            var fixture = new GameObject("Landing lane test");
            var camera = fixture.AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.1f, 0.16f, 0.25f);
            camera.transform.position = new Vector3(0, 4, -7);
            camera.transform.LookAt(Vector3.zero);
            camera.orthographic = true;
            camera.orthographicSize = 3;
            var light = fixture.AddComponent<Light>();
            light.type = LightType.Directional;
            var target = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var crate = GameObject.CreatePrimitive(PrimitiveType.Cube);
            target.transform.SetParent(fixture.transform, false);
            crate.transform.SetParent(fixture.transform, false);
            target.transform.position = Vector3.zero;
            target.transform.localScale = new Vector3(1.8f, 0.14f, 1.8f);
            crate.transform.position = new Vector3(config.landingLane, 0.6f, 0);
            var targetMaterial = target.GetComponent<Renderer>().material;
            var crateMaterial = crate.GetComponent<Renderer>().material;
            targetMaterial.color = new Color(0.16f, 0.8f, 0.9f);
            crateMaterial.color = new Color(1f, 0.36f, 0.18f);
            try
            {
                yield return null;
                Debug.Log("Workflow demo landing lane");
                yield return new WaitForSecondsRealtime(1f);
                Assert.That(crate.transform.position.x, Is.EqualTo(target.transform.position.x),
                    "The saved landingLane should align the crate with the target.");
            }
            finally
            {
                Object.Destroy(fixture);
                Object.Destroy(targetMaterial);
                Object.Destroy(crateMaterial);
            }
        }
    }
}
