using NUnit.Framework;

/// <summary>
/// HUD配置ロック（docs/system-gap-analysis.md 6 章 HUD/Settings）。
/// 編集画面はロック設定をそのまま引き継ぎ、編集を終えたら必ずロックへ戻ることを固定する。
/// </summary>
[TestFixture]
public class HudLayoutLockTests
{
    [TearDown]
    public void TearDown()
    {
        // 静的状態がテスト間に漏れないよう、編集中なら必ず破棄側で閉じる（保存はしない）。
        if (FrostHudLayoutManager.IsEditing)
            FrostHudLayoutManager.CancelEdit();
    }

    [Test]
    public void OutsideEditing_LayoutIsLocked()
    {
        Assert.That(FrostHudLayoutManager.IsEditing, Is.False);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.True);
    }

    [Test]
    public void BeginEdit_UnlocksWhenTheSettingIsOff()
    {
        FrostHudLayoutManager.BeginEdit(locked: false);

        Assert.That(FrostHudLayoutManager.IsEditing, Is.True);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.False);
    }

    [Test]
    public void BeginEdit_KeepsTheLockWhenTheSettingIsOn()
    {
        FrostHudLayoutManager.BeginEdit(locked: true);

        Assert.That(FrostHudLayoutManager.IsEditing, Is.True);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.True);
    }

    /// <summary>
    /// FinishEdit は常にロックへ戻すため、次に編集を開くときは呼び出し側の指定で
    /// 上書きされないと、2 回目以降がロックされたままになる。
    /// </summary>
    [Test]
    public void BeginEdit_UnlocksAgainAfterAPreviousSessionEnded()
    {
        FrostHudLayoutManager.BeginEdit(locked: false);
        FrostHudLayoutManager.CancelEdit();
        Assert.That(FrostHudLayoutManager.IsLocked, Is.True);

        FrostHudLayoutManager.BeginEdit(locked: false);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.False);
    }

    [Test]
    public void CancelEdit_LeavesEditingAndRestoresTheLock()
    {
        FrostHudLayoutManager.BeginEdit(locked: false);
        FrostHudLayoutManager.CancelEdit();

        Assert.That(FrostHudLayoutManager.IsEditing, Is.False);
        Assert.That(FrostHudLayoutManager.IsLocked, Is.True);
        Assert.That(FrostHudLayoutManager.IsDirty, Is.False);
    }
}
