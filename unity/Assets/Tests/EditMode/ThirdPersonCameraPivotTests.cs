using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public class ThirdPersonCameraPivotTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Set(ThirdPersonCamera camera, string name, object value) => typeof(ThirdPersonCamera).GetField(name, Flags).SetValue(camera, value);
    private static float Get(ThirdPersonCamera camera, string name) => (float)typeof(ThirdPersonCamera).GetField(name, Flags).GetValue(camera);

    [Test]
    public void PivotHeightChangesWithoutChangingCollisionDistanceOrMinimum()
    {
        var target = new GameObject("Camera test target");
        var cameraObject = new GameObject("Camera test camera");
        var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
        try
        {
            target.transform.position = new Vector3(0,10000,0);
            wall.transform.position = target.transform.position + new Vector3(0,0,-3);
            wall.transform.localScale = new Vector3(10,10,.5f);
            cameraObject.AddComponent<Camera>();
            var camera = cameraObject.AddComponent<ThirdPersonCamera>();
            Assert.That(Get(camera,"pivotHeight"), Is.EqualTo(.65f).Within(.0001f));
            Assert.That(Get(camera,"minDistance"), Is.EqualTo(1.5f).Within(.0001f));
            camera.SetTarget(target.transform);
            Physics.SyncTransforms();
            float[] heights = { 1.6f, .65f };
            var results = new float[2];
            for (int i=0;i<heights.Length;i++)
            {
                Set(camera,"pivotHeight",heights[i]);Set(camera,"pivotInitialized",false);Set(camera,"pitch",0f);Set(camera,"yaw",0f);Set(camera,"currentDistance",5f);
                typeof(ThirdPersonCamera).GetMethod("LateUpdate",Flags).Invoke(camera,null);
                results[i]=Get(camera,"currentDistance");
            }
            Assert.That(results[0], Is.GreaterThan(1.5f).And.LessThan(5f));
            Assert.That(results[1], Is.EqualTo(results[0]).Within(.001f));
            wall.transform.position = target.transform.position + new Vector3(0,0,-1); Physics.SyncTransforms();
            Set(camera,"pivotInitialized",false);Set(camera,"currentDistance",5f);
            typeof(ThirdPersonCamera).GetMethod("LateUpdate",Flags).Invoke(camera,null);
            Assert.That(Get(camera,"currentDistance"), Is.EqualTo(1.5f).Within(.001f));
        }
        finally
        {
            Object.DestroyImmediate(wall);Object.DestroyImmediate(cameraObject);Object.DestroyImmediate(target);
        }
    }
}
