using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public sealed class FrostWorldTests
{
    [TearDown]
    public void TearDown()
    {
        FrostWorldOverlayPresenter.ResetForTests();
    }

    [Test]
    public void NameplatePool_EnforcesMaxVisibleAndSortsByDistance()
    {
        var candidates = new List<FrostNameplateCandidate>();
        for (int i = 0; i < 30; i++)
            candidates.Add(new FrostNameplateCandidate(i, $"敵{i}", i + 1, 80, 100, true, (30 - i) * 10f));

        // サーバー未確定 HP の候補は近くても除外される。
        candidates.Add(new FrostNameplateCandidate(999, "未確定", 5, 100, 100, false, 0.1f));

        List<FrostNameplateDisplay> visible = FrostNameplatePool.SelectVisible(candidates);
        Assert.That(visible, Has.Count.EqualTo(FrostNameplatePool.MaxVisible));
        Assert.That(visible[0].Key, Is.EqualTo(29));
        Assert.That(visible[0].Title, Is.EqualTo("敵29  Lv.30"));
        Assert.That(visible[0].HpLow, Is.False);
        Assert.That(visible.Exists(item => item.Key == 999), Is.False);
    }

    [Test]
    public void NameplatePool_MarksLowHealthBelowThreshold()
    {
        var candidates = new[]
        {
            new FrostNameplateCandidate(1, "スライム", 3, 34, 100, true, 4f),
            new FrostNameplateCandidate(2, "スライム", 3, 35, 100, true, 9f),
        };

        List<FrostNameplateDisplay> visible = FrostNameplatePool.SelectVisible(candidates);
        Assert.That(visible, Has.Count.EqualTo(2));
        Assert.That(visible[0].HpLow, Is.True);
        Assert.That(visible[1].HpLow, Is.False);
    }

    [Test]
    public void DamageNumberPool_EnforcesCapacityReusesOldestAndExpires()
    {
        var pool = new FrostDamageNumberPool(capacity: 4, lifetime: 0.8f);
        Assert.That(pool.Spawn(1, 0, 0f), Is.EqualTo(-1));

        pool.Spawn(10, 100, 1.0f);
        pool.Spawn(11, 200, 1.1f);
        pool.Spawn(12, 300, 1.2f);
        pool.Spawn(13, 400, 1.3f);
        Assert.That(pool.ActiveCount, Is.EqualTo(4));

        // 上限超過時は最古（1.0f のスロット 0）を再利用し、件数は増えない。
        int reused = pool.Spawn(14, 500, 1.4f);
        Assert.That(reused, Is.EqualTo(0));
        Assert.That(pool.ActiveCount, Is.EqualTo(4));
        Assert.That(pool.Slots[0].EntityId, Is.EqualTo(14));
        Assert.That(pool.Slots[0].Amount, Is.EqualTo(500));

        // 0.4 秒経過で半分フェード、0.8 秒経過で寿命切れ。
        pool.Tick(1.8f);
        Assert.That(pool.Slots[0].Active, Is.True);
        Assert.That(pool.Slots[0].Alpha, Is.EqualTo(0.5f).Within(0.01f));

        pool.Tick(2.25f);
        Assert.That(pool.ActiveCount, Is.EqualTo(0));
    }

    [Test]
    public void Installer_InstallsFrostWorldOverlay()
    {
        var frostHost = new GameObject("Frost world test");
        try
        {
            Client client = frostHost.AddComponent<Client>();
            ClientRuntimeFeatureInstaller.Install(client);
            Assert.That(frostHost.GetComponent<FrostWorldOverlayPresenter>(), Is.Not.Null);
        }
        finally
        {
            Object.DestroyImmediate(frostHost);
        }
    }
}
