using NUnit.Framework;
using UnityEngine;

/// <summary>プレビュー複製がワールドへ影響しないための隔離処理を検証します。</summary>
[TestFixture]
public class CharacterPreviewRendererTests
{
    private GameObject _root;

    [TearDown]
    public void TearDown()
    {
        if (_root != null)
            Object.DestroyImmediate(_root);
    }

    [Test]
    public void PrepareVisualCloneForPreview_UsesDedicatedLayerAndDisablesWorldComponents()
    {
        _root = new GameObject("PreviewVisual");
        var collider = _root.AddComponent<BoxCollider>();
        var rigidbody = _root.AddComponent<Rigidbody>();
        var behaviour = _root.AddComponent<CharacterPreviewRendererTestBehaviour>();
        var audio = _root.AddComponent<AudioSource>();
        var child = new GameObject("VisualChild");
        child.transform.SetParent(_root.transform, false);

        FrostAvatarPreviewHelpers.PrepareVisualCloneForPreview(_root);

        Assert.That(_root.layer, Is.EqualTo(FrostAvatarPreviewHelpers.PreviewLayer));
        Assert.That(child.layer, Is.EqualTo(FrostAvatarPreviewHelpers.PreviewLayer));
        Assert.That(collider.enabled, Is.False);
        Assert.That(rigidbody.detectCollisions, Is.False);
        Assert.That(rigidbody.isKinematic, Is.True);
        Assert.That(behaviour.enabled, Is.False);
        Assert.That(audio.enabled, Is.False);
    }

    [Test]
    public void FindVisualRoot_ReturnsTheEntityDirectChildSoSiblingRenderersAreKept()
    {
        _root = new GameObject("LocalEntity");
        var visualRoot = new GameObject("VisualRoot");
        visualRoot.transform.SetParent(_root.transform, false);

        var animatorChild = new GameObject("AnimatedBody");
        animatorChild.transform.SetParent(visualRoot.transform, false);
        animatorChild.AddComponent<Animator>();

        var siblingRenderer = new GameObject("WeaponRenderer");
        siblingRenderer.transform.SetParent(visualRoot.transform, false);
        siblingRenderer.AddComponent<MeshFilter>();
        siblingRenderer.AddComponent<MeshRenderer>();

        Transform result = FrostAvatarPreviewHelpers.FindVisualRoot(_root);

        Assert.That(result, Is.SameAs(visualRoot.transform));
        Assert.That(result.GetComponentInChildren<MeshRenderer>(true), Is.SameAs(siblingRenderer.GetComponent<MeshRenderer>()));
    }

    [Test]
    public void FindVisualRoot_UsesRendererFallbackForAnimatorlessVisual()
    {
        _root = new GameObject("OfflinePlayer");
        var visualRoot = new GameObject("ProceduralAvatar");
        visualRoot.transform.SetParent(_root.transform, false);
        var rendererChild = new GameObject("Torso");
        rendererChild.transform.SetParent(visualRoot.transform, false);
        rendererChild.AddComponent<MeshFilter>();
        rendererChild.AddComponent<MeshRenderer>();

        Transform result = FrostAvatarPreviewHelpers.FindVisualRoot(_root);

        Assert.That(result, Is.SameAs(visualRoot.transform));
    }

    [Test]
    public void NormalizePreviewAnimator_DisablesRootMotionAndKeepsItAlwaysAnimating()
    {
        _root = new GameObject("PreviewAnimator");
        Animator animator = _root.AddComponent<Animator>();
        animator.applyRootMotion = true;
        animator.cullingMode = AnimatorCullingMode.CullCompletely;

        FrostAvatarPreviewHelpers.NormalizePreviewAnimator(animator);

        Assert.That(animator.applyRootMotion, Is.False);
        Assert.That(animator.cullingMode, Is.EqualTo(AnimatorCullingMode.AlwaysAnimate));
        Assert.That(animator.enabled, Is.True);
    }

    [Test]
    public void CalculatePreviewRotation_AppliesOnlyTheRequestedHorizontalYaw()
    {
        Quaternion baseRotation = Quaternion.Euler(0f, 25f, 0f);

        Quaternion result = FrostAvatarPreviewHelpers.CalculatePreviewRotation(baseRotation, 90f);

        Assert.That(Quaternion.Angle(result, Quaternion.Euler(0f, 115f, 0f)), Is.LessThan(0.01f));
    }

    [Test]
    public void CalculatePreviewFieldOfView_ZoomsDedicatedCameraAndClampsRange()
    {
        Assert.That(FrostAvatarPreviewHelpers.CalculatePreviewFieldOfView(30f, 1f), Is.EqualTo(27.5f));
        Assert.That(FrostAvatarPreviewHelpers.CalculatePreviewFieldOfView(30f, 0.01f), Is.EqualTo(27.5f));
        Assert.That(FrostAvatarPreviewHelpers.CalculatePreviewFieldOfView(30f, -1f), Is.EqualTo(32.5f));
        Assert.That(
            FrostAvatarPreviewHelpers.CalculatePreviewFieldOfView(FrostAvatarPreviewHelpers.PreviewMinimumFieldOfView, 99f),
            Is.EqualTo(FrostAvatarPreviewHelpers.PreviewMinimumFieldOfView));
        Assert.That(
            FrostAvatarPreviewHelpers.CalculatePreviewFieldOfView(FrostAvatarPreviewHelpers.PreviewMaximumFieldOfView, -99f),
            Is.EqualTo(FrostAvatarPreviewHelpers.PreviewMaximumFieldOfView));
    }

    [Test]
    public void CalculatePreviewFramingDistance_AlwaysUsesDefaultFovSoRecreatedPreviewKeepsZoom()
    {
        float expected = 1f / Mathf.Tan(FrostAvatarPreviewHelpers.PreviewDefaultFieldOfView * 0.5f * Mathf.Deg2Rad)
            * FrostAvatarPreviewHelpers.PreviewFramingPadding;

        Assert.That(FrostAvatarPreviewHelpers.CalculatePreviewFramingDistance(1f), Is.EqualTo(expected).Within(0.0001f));
        Assert.That(
            FrostAvatarPreviewHelpers.CalculatePreviewFramingDistance(0.1f),
            Is.EqualTo(FrostAvatarPreviewHelpers.CalculatePreviewFramingDistance(0.5f)).Within(0.0001f));
    }

    [Test]
    public void PreviewRenderSettings_UsePortraitAspectAndCalmDedicatedLight()
    {
        Assert.That(FrostAvatarPreviewHelpers.PreviewTextureWidth, Is.EqualTo(384));
        Assert.That(FrostAvatarPreviewHelpers.PreviewTextureHeight, Is.EqualTo(512));
        Assert.That(FrostAvatarPreviewHelpers.PreviewAspectRatio, Is.EqualTo(0.75f).Within(0.0001f));
        Assert.That(FrostAvatarPreviewHelpers.PreviewLightIntensity, Is.EqualTo(0.7f));
    }

    [Test]
    public void AvatarRig_RefreshAndReleaseTwice_IsSafe()
    {
        var rig = new FrostAvatarRig();
        Assert.DoesNotThrow(() =>
        {
            rig.Refresh(force: true);
            rig.Release();
            rig.Refresh(force: true);
            rig.Release();
            rig.Release();
        });
    }
}

/// <summary>Unity の AddComponent が確実に生成できる top-level のテスト用コンポーネント。</summary>
public sealed class CharacterPreviewRendererTestBehaviour : MonoBehaviour
{
}
