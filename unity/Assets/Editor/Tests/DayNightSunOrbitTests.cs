using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public sealed class DayNightSunOrbitTests
{
    private GameObject root;
    private DayNightController clock;
    private static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    [SetUp] public void SetUp() { root = new GameObject("Sun orbit test"); clock = root.AddComponent<DayNightController>(); }
    [TearDown] public void TearDown() { Object.DestroyImmediate(root); }
    private Vector3 Direction(float hour) => (Vector3)typeof(DayNightController).GetMethod("GetCelestialDirection", Flags).Invoke(clock, new object[] { hour });

    [Test] public void DefaultNoonHasSeventyDegreeElevationAndSouthernAzimuth()
    {
        Vector3 d = Direction(12f);
        Assert.That(d.magnitude, Is.EqualTo(1f).Within(1e-5f));
        Assert.That(Mathf.Asin(d.y) * Mathf.Rad2Deg, Is.EqualTo(70f).Within(0.001f));
        Assert.That(d.z, Is.LessThan(-0.34f));
        Assert.That(Mathf.Abs(d.x), Is.LessThan(1e-5f));
    }

    [Test] public void OrbitIsContinuousAcrossMidnightAndSunAndMoonStayOpposite()
    {
        Assert.That(Vector3.Distance(Direction(0f), Direction(24f)), Is.LessThan(1e-5f));
        foreach (float hour in new[] { 0f, 6f, 7.5f, 12f, 16.5f, 18f })
        {
            Assert.That(Direction(hour).magnitude, Is.EqualTo(1f).Within(1e-5f));
            Assert.That(Vector3.Distance(Direction(hour), -Direction(hour + 12f)), Is.LessThan(1e-5f));
            Assert.That(Vector3.Angle(Direction(hour - 0.001f), Direction(hour + 0.001f)), Is.LessThan(0.1f));
        }
    }

    [Test] public void ConfiguredAzimuthAndElevationChangeNoonDirection()
    {
        typeof(DayNightController).GetField("_noonSunAzimuth", Flags).SetValue(clock, 90f);
        typeof(DayNightController).GetField("_noonSunElevation", Flags).SetValue(clock, 65f);
        Vector3 d = Direction(12f);
        Assert.That(d.x, Is.EqualTo(Mathf.Cos(65f * Mathf.Deg2Rad)).Within(1e-5f));
        Assert.That(d.y, Is.EqualTo(Mathf.Sin(65f * Mathf.Deg2Rad)).Within(1e-5f));
        Assert.That(Mathf.Abs(d.z), Is.LessThan(1e-5f));
    }

    [Test] public void ApplyHourDimsNightReflectionsAndUpdatesAndRestoresNightFactorGlobal()
    {
        float initialReflectionIntensity = RenderSettings.reflectionIntensity;
        RenderSettings.reflectionIntensity = 1f;
        var sunObject = new GameObject("Test Sun");
        var moonObject = new GameObject("Test Moon");
        var bounceObject = new GameObject("Test Bounce");
        var skyShader = Shader.Find("SeamlessMMO/DayNight/Skybox") ?? Shader.Find("Hidden/InternalErrorShader");
        var skyMaterial = new Material(skyShader);
        try
        {
            clock.SetInstallerReferences(
                sunObject.AddComponent<Light>(),
                moonObject.AddComponent<Light>(),
                bounceObject.AddComponent<Light>(),
                skyMaterial);

            clock.ApplyHour(12f);
            Assert.That(Shader.GetGlobalFloat("_DayNightNightFactor"), Is.EqualTo(0f).Within(1e-4f));
            Assert.That(RenderSettings.reflectionIntensity, Is.EqualTo(1f).Within(1e-4f));

            clock.ApplyHour(0f);
            Assert.That(Shader.GetGlobalFloat("_DayNightNightFactor"), Is.EqualTo(1f).Within(1e-4f));
            Assert.That(RenderSettings.reflectionIntensity, Is.EqualTo(0.05f).Within(1e-4f));

            clock.StopPreview();
            Assert.That(Shader.GetGlobalFloat("_DayNightNightFactor"), Is.EqualTo(0f).Within(1e-4f));
            Assert.That(RenderSettings.reflectionIntensity, Is.EqualTo(1f).Within(1e-4f));
        }
        finally
        {
            clock.StopPreview();
            RenderSettings.reflectionIntensity = initialReflectionIntensity;
            Shader.SetGlobalFloat("_DayNightNightFactor", 0f);
            Object.DestroyImmediate(skyMaterial);
            Object.DestroyImmediate(sunObject);
            Object.DestroyImmediate(moonObject);
            Object.DestroyImmediate(bounceObject);
        }
    }
}
