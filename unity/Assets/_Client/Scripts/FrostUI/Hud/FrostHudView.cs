using UnityEngine;
using UnityEngine.UIElements;

/// <summary>HUD の UXML を読み込んで Frost のレイヤーへ載せる補助。</summary>
public static class FrostHudView
{
    /// <summary>UXML を読み込み、指定名のルート要素を取り出す。見つからなければ <see langword="null"/>。</summary>
    /// <param name="resourcePath">Resources からの UXML パス（拡張子なし）。</param>
    /// <param name="rootName">取り出すルート要素の name。</param>
    public static VisualElement Load(string resourcePath, string rootName)
    {
        var asset = Resources.Load<VisualTreeAsset>(resourcePath);
        if (asset == null)
        {
            Debug.LogError($"Frost UI の UXML を読み込めませんでした: {resourcePath}");
            return null;
        }

        VisualElement instance = asset.Instantiate();
        VisualElement root = instance.Q<VisualElement>(rootName);
        root?.RemoveFromHierarchy();
        return root;
    }

    /// <summary>UXML を読み込み、ルートを指定レイヤーへ登録して返す。</summary>
    public static VisualElement Attach(FrostUiRoot root, FrostUiRoot.Layer layer, string resourcePath, string rootName)
    {
        VisualElement view = Load(resourcePath, rootName);
        if (view != null && root != null)
        {
            root.RegisterView(layer, view);
            if (layer == FrostUiRoot.Layer.Hud)
                FrostHudLayoutManager.RegisterKnown(view, rootName);
        }

        return view;
    }

    /// <summary>ホスト要素へバーを作って入れる。</summary>
    public static FrostBar AddBar(VisualElement host, params string[] classes)
    {
        var bar = new FrostBar();
        foreach (string cls in classes)
            bar.AddToClassList(cls);

        host.Add(bar);
        return bar;
    }
}
