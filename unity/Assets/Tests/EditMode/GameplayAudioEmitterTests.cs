using System.Reflection;
using NetworkPackets.Combat;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public sealed class GameplayAudioEmitterTests
{
    [Test]
    public void CombatBudget_ReservesNearSlotsAndFullDurationThenReleases()
    {
        var host = new GameObject("BudgetTest"); var source = host.AddComponent<AudioSource>();
        GameplayAudioVoiceBudget.Reset();
        try
        {
            for (int i = 0; i < 6; i++) Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, .1f, .1f, 10, 0, .8, out _), Is.True);
            Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, .1f, .1f, 10, .4, .8, out _), Is.False);
            for (int i = 0; i < 2; i++) Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, .1f, .1f, 1, .4, .8, out _), Is.True);
            Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, .1f, .1f, 1, .7, .8, out _), Is.False);
            Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, .1f, .1f, 10, .81, .8, out _), Is.True);
            Object.DestroyImmediate(host);
            host = new GameObject("ReplacementBudgetTest"); source = host.AddComponent<AudioSource>();
            Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, 1, .65f, 1, .82, 1, out float gain), Is.True);
            Assert.That(gain, Is.EqualTo(.65f).Within(.0001f));
        }
        finally { Object.DestroyImmediate(host); GameplayAudioVoiceBudget.Reset(); }
    }

    [Test]
    public void CombatBudget_LimitsPeakSumAndKeepsNearHeadroom()
    {
        var host = new GameObject("PeakBudgetTest"); var source = host.AddComponent<AudioSource>();
        GameplayAudioVoiceBudget.Reset();
        try
        {
            Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, 1, 1, 10, 0, 1, out float farGain), Is.True);
            Assert.That(farGain, Is.EqualTo(.45f).Within(.0001f));
            Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, 1, 1, 10, 0, 1, out _), Is.False);
            Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, 1, 1, 1, 0, 1, out float nearGain), Is.True);
            Assert.That(farGain + nearGain, Is.EqualTo(.65f).Within(.0001f));
            Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, 1, 1, 1, 0, 1, out _), Is.False);
            GameplayAudioVoiceBudget.Reset();
            Assert.That(GameplayAudioVoiceBudget.TryReserveAt(source, 1, .65f, 1, 0, 1, out _), Is.True);
        }
        finally { Object.DestroyImmediate(host); GameplayAudioVoiceBudget.Reset(); }
    }

    [Test]
    public void CombatBudget_PeakScanIncludesTailBeyondOneSecond()
    {
        GameplayAudioVoiceBudget.Reset();
        var clip = AudioClip.Create("LatePeak", 72000, 1, 48000, false);
        try
        {
            var data = new float[72000]; data[70000] = .8f; clip.SetData(data, 0);
            Assert.That(GameplayAudioVoiceBudget.EstimatePeak(clip), Is.EqualTo(.8f).Within(.0001f));
        }
        finally { Object.DestroyImmediate(clip); GameplayAudioVoiceBudget.Reset(); }
    }

    [Test]
    public void CombatDuckEnvelope_ReachesTargetWithoutCompoundingAndReleases()
    {
        float halfwayAttack = GameplayAudioWorldRuntime.AdvanceDuckMultiplier(1f, 0.5f, 0.03f, 0.06f, 0.65f);
        Assert.That(halfwayAttack, Is.EqualTo(0.75f).Within(0.0001f));
        float multiplier = GameplayAudioWorldRuntime.AdvanceDuckMultiplier(halfwayAttack, 0.5f, 0.03f, 0.06f, 0.65f);
        Assert.That(multiplier, Is.EqualTo(0.5f).Within(0.0001f));

        float retriggered = GameplayAudioWorldRuntime.AdvanceDuckMultiplier(multiplier, 0.5f, 0.06f, 0.06f, 0.65f);
        Assert.That(retriggered, Is.EqualTo(0.5f).Within(0.0001f), "Retriggers extend hold instead of multiplying the duck.");

        float halfwayRelease = GameplayAudioWorldRuntime.AdvanceDuckMultiplier(retriggered, 1f, 0.325f, 0.06f, 0.65f);
        Assert.That(halfwayRelease, Is.EqualTo(0.75f).Within(0.0001f));
        float released = GameplayAudioWorldRuntime.AdvanceDuckMultiplier(halfwayRelease, 1f, 0.325f, 0.06f, 0.65f);
        Assert.That(released, Is.EqualTo(1f).Within(0.0001f));
        Assert.That(GameplayAudioWorldRuntime.IsCombatDuckEligible(true, 18f), Is.True);
        Assert.That(GameplayAudioWorldRuntime.IsCombatDuckEligible(true, 18.01f), Is.False);
        Assert.That(GameplayAudioWorldRuntime.IsCombatDuckEligible(false, 1f), Is.False);
        Assert.That(GameplayAudioWorldRuntime.CalculateDuckHoldUntil(0f, 1f, 0f, 0.5f, 0.06f, 0.45f), Is.EqualTo(0.51f).Within(0.0001f));
        Assert.That(GameplayAudioWorldRuntime.CalculateDuckHoldUntil(0f, 0.75f, 0f, 0.5f, 0.06f, 0.45f), Is.EqualTo(0.48f).Within(0.0001f));
        Assert.That(GameplayAudioWorldRuntime.CalculateDuckHoldUntil(0f, 0.5f, 0f, 0.5f, 0.06f, 0.45f), Is.EqualTo(0.45f).Within(0.0001f));
        Assert.That(GameplayAudioWorldRuntime.CalculateDuckHoldUntil(0.1f, 0.5f, 0.6f, 0.5f, 0.06f, 0.45f), Is.EqualTo(0.6f).Within(0.0001f));
    }

    [Test]
    public void AttackSwingMarker_IsDerivedFromSharedImpactTimeAndOnlyFiresOnCrossing()
    {
        float marker = PlayerActionAnimationPresenter.AttackSwingMarkerSeconds;

        Assert.That(marker, Is.EqualTo(CombatAnimationTiming.AttackImpactSeconds - 0.09f).Within(0.0001f));
        Assert.That(PlayerActionAnimationPresenter.HasReachedAttackSwingMarker(marker, marker), Is.False);
        Assert.That(PlayerActionAnimationPresenter.HasReachedAttackSwingMarker(marker - 0.001f, marker), Is.True);
        Assert.That(PlayerActionAnimationPresenter.HasReachedAttackSwingMarker(marker + 0.001f, marker + 0.02f), Is.False);
    }

    [Test]
    public void ImpactCatalog_MapsOnlyTheExplicitSurfaceAndProfileDefaultsToFlesh()
    {
        GameplayAudioCatalog catalog = ScriptableObject.CreateInstance<GameplayAudioCatalog>();
        AudioClip flesh = AudioClip.Create("Flesh", 32, 1, 48000, false);
        AudioClip metal = AudioClip.Create("Metal", 32, 1, 48000, false);
        AudioClip wood = AudioClip.Create("Wood", 32, 1, 48000, false);
        GameObject target = new("ImpactProfileTarget");
        try
        {
            catalog.ImpactFlesh = flesh;
            catalog.ImpactMetal = metal;
            catalog.ImpactWood = wood;

            Assert.That(GameplayAudioEmitter.ResolveImpactSurface(target), Is.EqualTo(GameplayAudioImpactSurface.Flesh));
            GameplayAudioImpactProfile profile = target.AddComponent<GameplayAudioImpactProfile>();
            FieldInfo surface = typeof(GameplayAudioImpactProfile).GetField("surface", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(surface, Is.Not.Null);
            surface.SetValue(profile, GameplayAudioImpactSurface.Metal);
            Assert.That(GameplayAudioEmitter.ResolveImpactSurface(target), Is.EqualTo(GameplayAudioImpactSurface.Metal));
            Assert.That(catalog.ResolveImpactClip(GameplayAudioImpactSurface.Flesh), Is.SameAs(flesh));
            Assert.That(catalog.ResolveImpactClip(GameplayAudioImpactSurface.Metal), Is.SameAs(metal));
            Assert.That(catalog.ResolveImpactClip(GameplayAudioImpactSurface.Wood), Is.SameAs(wood));
        }
        finally
        {
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(flesh);
            Object.DestroyImmediate(metal);
            Object.DestroyImmediate(wood);
            Object.DestroyImmediate(catalog);
        }
    }

    [Test]
    public void PendingSwing_CancelsWhenItsBoundPresenterIsDestroyed()
    {
        GameObject entity = new("PendingSwingEntity");
        try
        {
            GameplayAudioEmitter emitter = GameplayAudioEmitter.Ensure(entity);
            PlayerActionAnimationPresenter presenter = entity.AddComponent<PlayerActionAnimationPresenter>();
            typeof(GameplayAudioEmitter).GetField("_swingPresenter", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(emitter, presenter);
            typeof(GameplayAudioEmitter).GetField("_hasPendingAttackSwing", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(emitter, true);
            Object.DestroyImmediate(presenter);

            MethodInfo update = typeof(GameplayAudioEmitter).GetMethod(
                "UpdatePendingAttackSwing", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(update, Is.Not.Null);
            update.Invoke(emitter, null);

            Assert.That(emitter.HasPendingAttackSwing, Is.False,
                "Destroyed animation presenters must cancel their reservation instead of falling through to a timer sound.");
        }
        finally
        {
            Object.DestroyImmediate(entity);
        }
    }

    [Test]
    public void FootContact_RequiresRearmDownwardCrossingAndPreventsDistanceDoubleFire()
    {
        Assert.That(GameplayAudioEmitter.ShouldRearmFootContact(0.05f, 0f), Is.False);
        Assert.That(GameplayAudioEmitter.ShouldRearmFootContact(0.10f, 0f), Is.True);
        Assert.That(GameplayAudioEmitter.ShouldEmitFootContact(0.12f, 0.02f, 0f, true, 0.10f, 0.09f), Is.True);
        Assert.That(GameplayAudioEmitter.ShouldEmitFootContact(0.12f, 0.02f, 0f, false, 0.10f, 0.09f), Is.False);
        Assert.That(GameplayAudioEmitter.ShouldEmitFootContact(0.12f, 0.02f, 0f, true, 0.05f, 0.09f), Is.False);
        Assert.That(GameplayAudioEmitter.ShouldEmitFootContact(0.02f, 0.12f, 0f, true, 0.10f, 0.09f), Is.False);
        Assert.That(GameplayAudioEmitter.ShouldUseDistanceFootstepFallback(hasValidFootContacts: true), Is.False);
        Assert.That(GameplayAudioEmitter.ShouldUseDistanceFootstepFallback(hasValidFootContacts: false), Is.True);
        Assert.That(GameplayAudioEmitter.HasRecentFootMotion(0.15f), Is.True);
        Assert.That(GameplayAudioEmitter.HasRecentFootMotion(0.151f), Is.False);
    }

    [Test]
    public void SurfaceCatalog_UsesOnlyDirectTerrainLayerAndMaterialReferences()
    {
        GameplayAudioSurfaceCatalog catalog = ScriptableObject.CreateInstance<GameplayAudioSurfaceCatalog>();
        TerrainLayer grassLayer = new();
        Shader shader = Shader.Find("Universal Render Pipeline/Lit") ??
                        Shader.Find("Standard") ?? Shader.Find("Hidden/InternalErrorShader");
        Assert.That(shader, Is.Not.Null);
        Material stoneMaterial = new(shader);
        Material unrelatedMaterial = new(shader);
        try
        {
            catalog.TerrainLayers = new[]
            {
                new GameplayAudioSurfaceCatalog.TerrainLayerBinding
                {
                    TerrainLayer = grassLayer,
                    Surface = GameplayAudioFootstepSurface.Grass,
                },
            };
            catalog.Materials = new[]
            {
                new GameplayAudioSurfaceCatalog.MaterialBinding
                {
                    Material = stoneMaterial,
                    Surface = GameplayAudioFootstepSurface.Stone,
                },
            };

            Assert.That(catalog.ResolveTerrainLayer(grassLayer), Is.EqualTo(GameplayAudioFootstepSurface.Grass));
            Assert.That(catalog.ResolveTerrainLayer(null), Is.EqualTo(GameplayAudioFootstepSurface.Default));
            Assert.That(catalog.ResolveMaterial(stoneMaterial), Is.EqualTo(GameplayAudioFootstepSurface.Stone));
            Assert.That(catalog.ResolveMaterial(unrelatedMaterial), Is.EqualTo(GameplayAudioFootstepSurface.Default));
        }
        finally
        {
            Object.DestroyImmediate(unrelatedMaterial);
            Object.DestroyImmediate(stoneMaterial);
            Object.DestroyImmediate(grassLayer);
            Object.DestroyImmediate(catalog);
        }
    }

    [Test]
    public void FootstepCatalog_UsesLegacyFootstepsForUnmappedSurface()
    {
        GameplayAudioCatalog catalog = ScriptableObject.CreateInstance<GameplayAudioCatalog>();
        AudioClip legacy = AudioClip.Create("Legacy", 32, 1, 48000, false);
        AudioClip grass = AudioClip.Create("Grass", 32, 1, 48000, false);
        try
        {
            catalog.Footsteps = new[] { legacy };
            catalog.GrassFootsteps = new[] { grass };

            Assert.That(catalog.ResolveFootsteps(GameplayAudioFootstepSurface.Default), Is.SameAs(catalog.Footsteps));
            Assert.That(catalog.ResolveFootsteps(GameplayAudioFootstepSurface.Leaves), Is.SameAs(catalog.Footsteps));
            Assert.That(catalog.ResolveFootsteps(GameplayAudioFootstepSurface.Grass), Is.SameAs(catalog.GrassFootsteps));
        }
        finally
        {
            Object.DestroyImmediate(legacy);
            Object.DestroyImmediate(grass);
            Object.DestroyImmediate(catalog);
        }
    }

    [Test]
    public void SurfaceRegion_ResolvesOnlyItsOwnSceneAndBounds()
    {
        GameObject anchor = new("AudioSurfaceRegion");
        try
        {
            GameplayAudioSurfaceRegion region = anchor.AddComponent<GameplayAudioSurfaceRegion>();
            region.Configure(new Bounds(Vector3.zero, new Vector3(4f, 2f, 4f)), GameplayAudioFootstepSurface.Wood);
            MethodInfo onEnable = typeof(GameplayAudioSurfaceRegion).GetMethod(
                "OnEnable", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(onEnable, Is.Not.Null);
            onEnable.Invoke(region, null);

            Assert.That(GameplayAudioSurfaceRegion.TryResolve(anchor.scene, Vector3.zero, out GameplayAudioFootstepSurface surface), Is.True);
            Assert.That(surface, Is.EqualTo(GameplayAudioFootstepSurface.Wood));
            Assert.That(GameplayAudioSurfaceRegion.TryResolve(anchor.scene, Vector3.right * 10f, out _), Is.False);
        }
        finally
        {
            Object.DestroyImmediate(anchor);
        }
    }

    [Test]
    public void FootstepDistance_UsesOnlyGroundedOrdinaryPlanarMovement()
    {
        Vector3 origin = new(0f, 5f, 0f);
        Vector3 moved = new(1.2f, 50f, 0.9f);

        Assert.That(
            GameplayAudioEmitter.ResolveGroundedFootstepDistance(origin, moved, isGrounded: true, isDead: false, teleportDistance: 3f),
            Is.EqualTo(1.5f).Within(0.0001f));
        Assert.That(
            GameplayAudioEmitter.ResolveGroundedFootstepDistance(origin, origin, isGrounded: true, isDead: false, teleportDistance: 3f),
            Is.Zero);
        Assert.That(
            GameplayAudioEmitter.ResolveGroundedFootstepDistance(origin, moved, isGrounded: false, isDead: false, teleportDistance: 3f),
            Is.Zero);
        Assert.That(
            GameplayAudioEmitter.ResolveGroundedFootstepDistance(origin, moved, isGrounded: true, isDead: true, teleportDistance: 3f),
            Is.Zero);
        Assert.That(
            GameplayAudioEmitter.ResolveGroundedFootstepDistance(origin, new Vector3(4f, 5f, 0f), true, false, 3f),
            Is.Zero);
    }

    [Test]
    public void SoundEffectVolume_UsesCategoryOnceAndAllowsMute()
    {
        ClientMenuSettings settings = ClientMenuSettings.CreateDefaults(1920, 1080, 1);
        settings.SetValue(ClientSettingId.SoundEffectVolume, 0.25f);

        Assert.That(GameplayAudioEmitter.ResolveSoundEffectVolume(0.8f, settings), Is.EqualTo(0.2f).Within(0.0001f));

        settings.SetValue(ClientSettingId.SoundEffectVolume, 0f);
        Assert.That(GameplayAudioEmitter.ResolveSoundEffectVolume(0.8f, settings), Is.Zero);
    }

    [Test]
    public void EnsureSources_ToleratesDestroyedSettingsSingleton()
    {
        FieldInfo instance = typeof(ClientSettingsService).GetField(
            "<Instance>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(instance, Is.Not.Null);

        GameObject serviceHost = new("DestroyedSettingsService");
        GameObject entity = new("AudioEmitterWithDestroyedSettingsService");
        ClientSettingsService original = (ClientSettingsService)instance.GetValue(null);
        try
        {
            ClientSettingsService destroyedService = serviceHost.AddComponent<ClientSettingsService>();
            instance.SetValue(null, destroyedService);
            Object.DestroyImmediate(destroyedService);
            instance.SetValue(null, destroyedService);

            GameplayAudioEmitter emitter = GameplayAudioEmitter.Ensure(entity);
            foreach (string methodName in new[] { "EnsureSource", "EnsureHurtSource", "EnsureFoleySource" })
            {
                MethodInfo ensureSource = typeof(GameplayAudioEmitter).GetMethod(
                    methodName, BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.That(ensureSource, Is.Not.Null);
                Assert.DoesNotThrow(() => ensureSource.Invoke(emitter, null),
                    $"{methodName} must ignore the fake-null settings singleton left by a destroyed test fixture.");
            }
        }
        finally
        {
            instance.SetValue(null, original);
            Object.DestroyImmediate(entity);
            Object.DestroyImmediate(serviceHost);
        }
    }

    [Test]
    public void RuntimeAudioRegistration_AppliesMuteBeforePlaybackAndKeepsBaseVolume()
    {
        GameObject root = new("GameplayAudioEmitterTests");
        try
        {
            AudioSource source = root.AddComponent<AudioSource>();
            root.AddComponent<ClientAudioCategory>();
            ClientSettingsRuntimeApplicators applicators = root.AddComponent<ClientSettingsRuntimeApplicators>();
            ClientMenuSettings settings = ClientMenuSettings.CreateDefaults(1920, 1080, 1);

            settings.SetValue(ClientSettingId.SoundEffectVolume, 0f);
            applicators.RegisterAudioSource(settings, source, 1f);
            Assert.That(source.volume, Is.Zero);

            settings.SetValue(ClientSettingId.SoundEffectVolume, 0.5f);
            applicators.ApplyAudio(settings);
            Assert.That(source.volume, Is.EqualTo(0.5f).Within(0.0001f));
        }
        finally
        {
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void RemotePausedMovement_UsesCapsuleGroundProbeInsteadOfStaleMovementGroundedState()
    {
        GameObject ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
        GameObject player = new("RemotePlayer");
        try
        {
            ground.transform.position = new Vector3(0f, -0.5f, 0f);
            ground.transform.localScale = new Vector3(10f, 1f, 10f);
            player.transform.position = Vector3.up;
            PlayerMovement movement = player.AddComponent<PlayerMovement>();
            CapsuleCollider capsule = player.GetComponent<CapsuleCollider>();
            capsule.height = 2f;
            capsule.radius = 0.5f;
            capsule.center = Vector3.zero;
            movement.SetSimulationPaused(true);
            GameplayAudioEmitter emitter = GameplayAudioEmitter.Ensure(player);
            Physics.SyncTransforms();
            MethodInfo groundCheck = typeof(GameplayAudioEmitter).GetMethod(
                "IsGroundedForFootsteps", BindingFlags.Instance | BindingFlags.NonPublic);

            Assert.That(groundCheck, Is.Not.Null);
            Assert.That((bool)groundCheck.Invoke(emitter, new object[] { 1f }), Is.True);

            player.transform.position = new Vector3(0f, 2f, 0f);
            Physics.SyncTransforms();
            FieldInfo groundedState = typeof(PlayerMovement).GetField("isGrounded", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(groundedState, Is.Not.Null);
            groundedState.SetValue(movement, true);
            Assert.That((bool)groundCheck.Invoke(emitter, new object[] { 1f }), Is.False);
        }
        finally
        {
            Object.DestroyImmediate(player);
            Object.DestroyImmediate(ground);
        }
    }

    [Test]
    public void PausedGroundedMovement_PreservesFootstepDistanceAcrossStationaryFrames()
    {
        GameObject ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
        GameObject player = new("PausedFootstepPlayer");
        try
        {
            Assert.That(GameplayAudioCatalog.Load(), Is.Not.Null, "GameplayAudioCatalog must be available to exercise footstep playback.");
            ground.transform.position = new Vector3(0f, -0.5f, 0f);
            ground.transform.localScale = new Vector3(10f, 1f, 10f);
            player.transform.position = Vector3.up;
            PlayerMovement movement = player.AddComponent<PlayerMovement>();
            CapsuleCollider capsule = player.GetComponent<CapsuleCollider>();
            capsule.height = 2f;
            capsule.radius = 0.5f;
            capsule.center = Vector3.zero;
            movement.SetSimulationPaused(true);
            GameplayAudioEmitter emitter = GameplayAudioEmitter.Ensure(player);
            MethodInfo track = typeof(GameplayAudioEmitter).GetMethod(
                "TrackFootsteps", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(track, Is.Not.Null);
            Physics.SyncTransforms();
            track.Invoke(emitter, null); // initial position only

            for (int step = 0; step < 4; step++)
            {
                player.transform.position += Vector3.right * 0.42f;
                Physics.SyncTransforms();
                track.Invoke(emitter, null);
                track.Invoke(emitter, null); // an interpolated stationary frame must retain the accumulated distance.
            }

            Assert.That(player.GetComponentInChildren<AudioSource>(), Is.Not.Null,
                "Four 0.42m grounded movements exceed the 1.65m interval even with stationary interpolation frames.");
        }
        finally
        {
            Object.DestroyImmediate(player);
            Object.DestroyImmediate(ground);
        }
    }

    [Test]
    public void CombatHooks_PlayOnlyAcceptedAttackAndPositiveDamageOnTheirEntities()
    {
        const int attackerId = 976001;
        const int victimId = 976002;
        GameObject attacker = new("AudioAttacker");
        GameObject victim = new("AudioVictim");
        GameObject host = new("AudioCombatHost");
        try
        {
            GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
            Assert.That(catalog, Is.Not.Null, "GameplayAudioCatalog must be placed in Resources.");
            Assert.That(catalog.Attack, Is.Not.Null);
            Assert.That(catalog.ImpactFlesh, Is.Not.Null);
            Assert.That(catalog.ImpactMetal, Is.Not.Null);
            Assert.That(catalog.ImpactWood, Is.Not.Null);
            Assert.That(catalog.Hurt, Is.Not.Null);

            NetworkEntityManager.RegisterEntity(attackerId, attacker);
            NetworkEntityManager.RegisterEntity(victimId, victim);
            ClientCombatSystem combat = host.AddComponent<ClientCombatSystem>();
            MethodInfo accepted = typeof(ClientCombatSystem).GetMethod(
                "OnCombatActionAccepted", BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo damaged = typeof(ClientCombatSystem).GetMethod(
                "OnEntityDamagedReceived", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(accepted, Is.Not.Null);
            Assert.That(damaged, Is.Not.Null);

            accepted.Invoke(combat, new object[]
            {
                new CombatActionAcceptedPacket { EntityId = attackerId, ActionKind = (int)CombatActionKind.Dodge },
            });
            Assert.That(attacker.GetComponent<AudioSource>(), Is.Null, "Dodge must not use the attack sound.");

            accepted.Invoke(combat, new object[]
            {
                new CombatActionAcceptedPacket { EntityId = attackerId, ActionKind = (int)CombatActionKind.Attack },
            });
            Assert.That(attacker.GetComponent<AudioSource>(), Is.Not.Null, "Accepted attack must create the attacker audio emitter.");
            Assert.That(attacker.GetComponent<GameplayAudioEmitter>().HasPendingAttackSwing, Is.True,
                "Accepted attack must wait for its animation marker instead of playing an immediate impact.");

            accepted.Invoke(combat, new object[]
            {
                new CombatActionAcceptedPacket { EntityId = attackerId, ActionKind = (int)CombatActionKind.Dodge },
            });
            Assert.That(attacker.GetComponent<GameplayAudioEmitter>().HasPendingAttackSwing, Is.False,
                "A later non-attack action must cancel the old swing reservation.");

            damaged.Invoke(combat, new object[]
            {
                new EntityDamagedPacket { EntityId = victimId, AttackerEntityId = attackerId, Amount = 0, RemainingHealth = 30 },
            });
            Assert.That(victim.GetComponent<AudioSource>(), Is.Null, "Zero damage must not emit hurt audio.");

            damaged.Invoke(combat, new object[]
            {
                new EntityDamagedPacket { EntityId = victimId, AttackerEntityId = attackerId, Amount = 4, RemainingHealth = 26 },
            });
            Assert.That(victim.GetComponent<AudioSource>(), Is.Not.Null, "Positive damage must create the victim audio emitter.");
            Assert.That(victim.GetComponentsInChildren<AudioSource>(true), Has.Length.EqualTo(2),
                "Material impact and hurt must use independent sources so their one-shots do not couple.");
        }
        finally
        {
            GameObject dodgeVisual = GameObject.Find($"ActionStatusVisual_{attacker.transform.GetInstanceID()}");
            if (dodgeVisual != null)
                Object.DestroyImmediate(dodgeVisual);
            NetworkEntityManager.RemoveEntity(attackerId, recycle: false);
            NetworkEntityManager.RemoveEntity(victimId, recycle: false);
            Object.DestroyImmediate(host);
        }
    }
}
