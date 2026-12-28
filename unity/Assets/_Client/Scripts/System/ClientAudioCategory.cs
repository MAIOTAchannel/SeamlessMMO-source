using UnityEngine;

/// <summary>AudioSource を設定画面の個別音量へ明示的に分類するマーカー。</summary>
public sealed class ClientAudioCategory : MonoBehaviour
{
    public enum Kind { Music, SoundEffect, UserInterface, Voice }
    [SerializeField] private Kind kind = Kind.SoundEffect;
    public Kind Category => kind;

    /// <summary>ランタイム生成した AudioSource のカテゴリを明示設定する。</summary>
    public void SetCategory(Kind value) => kind = value;

    /// <summary>対象 GameObject にカテゴリマーカーを付与または更新して返す。</summary>
    public static ClientAudioCategory Ensure(GameObject host, Kind value)
    {
        if (host == null)
            return null;

        ClientAudioCategory category = host.TryGetComponent(out ClientAudioCategory existing)
            ? existing
            : host.AddComponent<ClientAudioCategory>();
        category.SetCategory(value);
        return category;
    }
}
