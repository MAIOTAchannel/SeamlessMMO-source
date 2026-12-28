using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public sealed class GameplayParticleRuntimeTests
{
    [TearDown]
    public void TearDown()
    {
        GameplayParticleRuntime.ClearAll();
        GameplayParticleRuntime.ClearStyleCachesForTests();
    }

    [Test]
    public void Catalog_ContainsEveryPublicKindWithABoundedVisualStyle()
    {
        foreach (GameplayParticleKind kind in System.Enum.GetValues(typeof(GameplayParticleKind)))
        {
            Assert.That(GameplayParticleCatalog.TryGet(kind, out GameplayParticleCatalog.Style style), Is.True, kind.ToString());
            Assert.That(style.ParticleCount, Is.InRange(1, 28), kind.ToString());
            Assert.That(style.MinLifetime, Is.GreaterThan(0f), kind.ToString());
            Assert.That(style.MaxLifetime, Is.GreaterThanOrEqualTo(style.MinLifetime), kind.ToString());
            Assert.That(style.StartColor.a, Is.GreaterThan(0f), kind.ToString());
            Assert.That(style.EndColor.a, Is.EqualTo(0f), kind.ToString());
            Assert.That(GameplayParticleRuntime.GetPreviewParticleCount(kind), Is.EqualTo(style.ParticleCount), kind.ToString());
            Assert.That(GameplayParticleRuntime.GetPreviewSimulationTime(kind), Is.GreaterThan(0f), kind.ToString());
        }
    }

    [Test]
    public void ConfigureSystem_UsesWorldSpaceFadeAndResourcesShader()
    {
        GameObject gameObject = new("ParticleTest");
        try
        {
            ParticleSystem system = gameObject.AddComponent<ParticleSystem>();
            GameplayParticleRuntime.ConfigureSystem(system, GameplayParticleKind.Heal, Vector3.up, 1f);

            Assert.That(system.main.simulationSpace, Is.EqualTo(ParticleSystemSimulationSpace.World));
            Assert.That(system.main.loop, Is.False);
            Assert.That(system.colorOverLifetime.enabled, Is.True);
            Assert.That(system.sizeOverLifetime.enabled, Is.True);
            Assert.That(system.colorOverLifetime.color.gradient.Evaluate(1f).a, Is.EqualTo(0f).Within(.0001f));
            Assert.That(system.GetComponent<ParticleSystemRenderer>().sharedMaterial, Is.Not.Null);
            Assert.That(system.GetComponent<ParticleSystemRenderer>().sharedMaterial.shader.name, Is.EqualTo("SeamlessMMO/Gameplay Particles/Soft Disc"));
        }
        finally
        {
            Object.DestroyImmediate(gameObject);
        }
    }

    [Test]
    public void ConfigureSystem_ReusesPerKindGradientAndPerFormSizeCurve()
    {
        GameplayParticleRuntime.ClearStyleCachesForTests();
        GameObject firstObject = new("ParticleCacheFirst");
        GameObject secondObject = new("ParticleCacheSecond");
        try
        {
            GameplayParticleRuntime.ConfigureSystem(firstObject.AddComponent<ParticleSystem>(), GameplayParticleKind.Slash, Vector3.up);
            GameplayParticleRuntime.ConfigureSystem(secondObject.AddComponent<ParticleSystem>(), GameplayParticleKind.Slash, Vector3.up);

            Assert.That(GameplayParticleRuntime.FadeGradientCacheCountForTests, Is.EqualTo(1));
            Assert.That(GameplayParticleRuntime.SizeCurveCacheCountForTests, Is.EqualTo(1));
        }
        finally
        {
            Object.DestroyImmediate(firstObject);
            Object.DestroyImmediate(secondObject);
        }
    }

    [Test]
    public void ConfigureSystem_NormalizesInvalidInputAndClampsScale()
    {
        GameObject gameObject = new("ParticleTest");
        try
        {
            ParticleSystem system = gameObject.AddComponent<ParticleSystem>();
            GameplayParticleRuntime.ConfigureSystem(system, GameplayParticleKind.Slash, new Vector3(float.NaN, 0f, 0f), float.PositiveInfinity);

            Assert.That(float.IsNaN(system.transform.up.x), Is.False);
            Assert.That(float.IsNaN(system.transform.up.y), Is.False);
            Assert.That(float.IsNaN(system.main.startSize.constantMin), Is.False);
            Assert.That(float.IsInfinity(system.main.startSize.constantMax), Is.False);
            Assert.That(Vector3.Distance(system.transform.up, Vector3.up), Is.LessThan(.0001f));
        }
        finally
        {
            Object.DestroyImmediate(gameObject);
        }
    }

    [Test]
    public void Pool_PrewarmRespectsSystemLimitAndClearAllDestroysSystems()
    {
        int created = GameplayParticleRuntime.PrewarmForTests(GameplayParticleRuntime.MaxPoolSystemsForTests + 8);

        Assert.That(created, Is.EqualTo(GameplayParticleRuntime.MaxPoolSystemsForTests));
        Assert.That(GameplayParticleRuntime.PoolForTests.Count, Is.EqualTo(GameplayParticleRuntime.MaxPoolSystemsForTests));
        Assert.That(GameplayParticleRuntime.PoolForTests, Has.All.Not.Null);
        foreach (ParticleSystem system in GameplayParticleRuntime.PoolForTests)
        {
            GameplayParticleRuntime.ConfigureSystem(system, GameplayParticleKind.Death, Vector3.up);
            Assert.That(system.main.maxParticles, Is.EqualTo(GameplayParticleRuntime.GetPreviewParticleCount(GameplayParticleKind.Death)));
            Assert.That(system.main.maxParticles, Is.LessThanOrEqualTo(GameplayParticleRuntime.MaxLiveParticlesForTests));
        }

        GameplayParticleRuntime.ClearAll();

        Assert.That(GameplayParticleRuntime.PoolForTests, Is.Empty);
    }

    [Test]
    public void EmitForTests_UsesActualFrameBudgetBeforeGrowingThePool()
    {
        int expectedPerEmission = GameplayParticleRuntime.GetPreviewParticleCount(GameplayParticleKind.Death);
        int expectedSuccesses = GameplayParticleRuntime.MaxParticlesPerFrameForTests / expectedPerEmission;

        for (int index = 0; index < expectedSuccesses; index++)
            Assert.That(GameplayParticleRuntime.EmitForTests(GameplayParticleKind.Death, new Vector3(index, 0f, 0f), Vector3.up), Is.True);

        Assert.That(GameplayParticleRuntime.EmitForTests(GameplayParticleKind.Death, Vector3.zero, Vector3.up), Is.False);
        Assert.That(GameplayParticleRuntime.PoolForTests.Count, Is.EqualTo(expectedSuccesses));
    }

    [Test]
    public void SettingsOff_ClearsExistingParticlesThroughTheActualSettingsChangedEvent()
    {
        GameObject createdSettingsObject = null;
        ClientSettingsService service = ClientSettingsService.Instance;
        if (service == null)
        {
            createdSettingsObject = new GameObject("ParticleSettingsTest");
            service = createdSettingsObject.AddComponent<ClientSettingsService>();
            MethodInfo awake = typeof(ClientSettingsService).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(awake, Is.Not.Null);
            awake.Invoke(service, null);
        }

        bool beganEdit = false;
        try
        {
            // 実行時も Runtime は唯一の Instance に購読する。重複したテスト用サービスを発火して
            // 見かけだけの確認にしないため、ここでも同じ Instance を変更する。
            Assert.That(service, Is.EqualTo(ClientSettingsService.Instance));
            Assert.That(service.IsEditing, Is.False, "このテストは未確定の設定編集を共有しません。");
            service.BeginEdit();
            beganEdit = true;
            Assert.That(GameplayParticleRuntime.EmitForTests(GameplayParticleKind.Death, Vector3.zero, Vector3.up), Is.True);
            Assert.That(GameplayParticleRuntime.PoolForTests, Is.Not.Empty);

            service.SetSettingValue(ClientSettingId.ParticleQuality, 0f);

            Assert.That(GameplayParticleRuntime.PoolForTests, Is.Empty);
        }
        finally
        {
            if (beganEdit && service != null && service.IsEditing)
                service.Rollback();
            if (createdSettingsObject != null)
                Object.DestroyImmediate(createdSettingsObject);
        }
    }
}
