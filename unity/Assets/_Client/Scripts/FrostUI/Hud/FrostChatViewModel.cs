using System;
using System.Collections.Generic;
using System.Text;

/// <summary>チャット1行の色分け種別。</summary>
public enum FrostChatLineTone
{
    /// <summary>周囲チャット。</summary>
    Say,

    /// <summary>パーティチャット。</summary>
    Party,

    /// <summary>全体チャット。</summary>
    Global,

    /// <summary>システム通知。</summary>
    System,

    /// <summary>活動ログ。</summary>
    Activity,
}

/// <summary>チャット1行の表示値。</summary>
public readonly struct FrostChatLineState
{
    /// <summary>送信者または種別の色分け。</summary>
    public readonly FrostChatLineTone Tone;

    /// <summary>送信者名または種別ラベル。</summary>
    public readonly string Prefix;

    /// <summary>本文。</summary>
    public readonly string Body;

    internal FrostChatLineState(FrostChatLineTone tone, string prefix, string body)
    {
        Tone = tone;
        Prefix = prefix;
        Body = body;
    }
}

/// <summary>
/// チャット入力中の文字列と IME 確定ガードを管理する。UnityEngine に依存しない。
/// </summary>
public sealed class FrostChatComposeBuffer
{
    /// <summary>クライアント側で受け付ける最大文字数。</summary>
    public const int MaxLength = 200;

    private static readonly ClientChatChannel[] ChannelOrder =
    {
        ClientChatChannel.Say,
        ClientChatChannel.Party,
        ClientChatChannel.Global,
    };

    private readonly StringBuilder _committed = new();
    private readonly StringBuilder _composition = new();
    private readonly ChatImeKeyGuard _imeKeyGuard = new();
    private int _channelIndex;

    /// <summary>選択中の送信先チャンネル番号（0=周囲, 1=パーティ, 2=全体）。</summary>
    public int ChannelIndex => _channelIndex;

    /// <summary>選択中の送信先チャンネル。</summary>
    public ClientChatChannel Channel => ChannelOrder[_channelIndex];

    /// <summary>確定済み文字列。</summary>
    public string CommittedText => _committed.ToString();

    /// <summary>IME の未確定文字列。</summary>
    public string CompositionText => _composition.ToString();

    /// <summary>未確定文字列が残っているか。</summary>
    public bool HasComposition => _composition.Length > 0;

    /// <summary>送信先チャンネルを番号で選ぶ。</summary>
    public void SelectChannel(int index)
    {
        _channelIndex = Math.Clamp(index, 0, ChannelOrder.Length - 1);
    }

    /// <summary>送信先チャンネルを次へ送る。</summary>
    public void CycleChannel()
    {
        _channelIndex = (_channelIndex + 1) % ChannelOrder.Length;
    }

    /// <summary>入力と IME 状態をすべて空にする（選択中チャンネルは維持）。</summary>
    public void ClearInput()
    {
        _committed.Clear();
        _composition.Clear();
        _imeKeyGuard.Reset();
    }

    /// <summary>IME の未確定文字列を更新する。</summary>
    public void SetComposition(string composition)
    {
        _composition.Clear();
        if (!string.IsNullOrEmpty(composition))
            _composition.Append(composition);

        _imeKeyGuard.NotifyCompositionChanged(_composition.Length > 0);
    }

    /// <summary>確定文字を1文字追加する。制御文字や上限超過は追加しない。</summary>
    public bool AppendChar(char c)
    {
        bool hadPendingComposition = _composition.Length > 0;
        if (hadPendingComposition)
            _composition.Clear();

        _imeKeyGuard.NotifyTextCommitted(hadPendingComposition);
        if (char.IsControl(c) || _committed.Length >= MaxLength)
            return hadPendingComposition;

        _committed.Append(c);
        return true;
    }

    /// <summary>確定済み文字列の末尾を1文字消す。</summary>
    public bool Backspace()
    {
        if (_committed.Length == 0)
            return false;

        _committed.Length--;
        return true;
    }

    /// <summary>この Update のコマンドキーを IME が使い切ったか判定する。</summary>
    public bool ConsumeCommandKeysThisUpdate(bool hasCommandKey)
        => _imeKeyGuard.ConsumeCommandKeysThisUpdate(_composition.Length > 0, hasCommandKey);

    /// <summary>入力欄の表示文字列を作る。未確定文字列は下線を付ける。</summary>
    public string BuildDisplayText()
    {
        string pending = _composition.Length == 0 ? string.Empty : $"<u>{_composition}</u>";
        return $"{_committed}{pending}|";
    }
}

/// <summary>チャット HUD の表示値・フィルタ計算。UnityEngine に依存しない。</summary>
public static class FrostChatViewModel
{
    /// <summary>フィルタ設定値（0〜2）を正規化する。</summary>
    public static int NormalizeFilterIndex(float value)
        => Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 0, 2);

    /// <summary>次のフィルタ番号を返す（すべて → チャット → ログ → すべて）。</summary>
    public static int NextFilterIndex(int index) => (NormalizeFilterIndex(index) + 1) % 3;

    /// <summary>フィルタの表示名。</summary>
    public static string DescribeFilter(int index) => NormalizeFilterIndex(index) switch
    {
        0 => FrostText.ChatFilterAll,
        1 => FrostText.ChatFilterChat,
        _ => FrostText.ChatFilterLog,
    };

    /// <summary>「表示: すべて」の形にする。</summary>
    public static string FormatFilterLabel(int index) => FrostText.ChatFilterPrefix + DescribeFilter(index);

    /// <summary>チャンネルの表示名。</summary>
    public static string DescribeChannel(ClientChatChannel channel) => channel switch
    {
        ClientChatChannel.Say => FrostText.ChatChannelSay,
        ClientChatChannel.Party => FrostText.ChatChannelParty,
        ClientChatChannel.Global => FrostText.ChatChannelGlobal,
        _ => channel.ToString(),
    };

    /// <summary>送信者名が空なら既定名へ補う。</summary>
    public static string ResolveSenderName(string displayName)
        => string.IsNullOrEmpty(displayName) ? FrostText.ChatDefaultSender : displayName;

    /// <summary>指定フィルタでその行を表示するか。</summary>
    public static bool ShouldDisplayLine(ClientChatLineKind kind, int filterIndex) => NormalizeFilterIndex(filterIndex) switch
    {
        1 => kind == ClientChatLineKind.Chat || kind == ClientChatLineKind.System,
        2 => kind == ClientChatLineKind.Activity,
        _ => true,
    };

    /// <summary>入力中かつ表示中のときだけポインタを要求する。</summary>
    public static bool ShouldRequestPointer(bool visible, bool composing) => visible && composing;

    /// <summary>受信行1件を表示値へ変換する。</summary>
    public static FrostChatLineState BuildLine(ClientChatLine line)
    {
        if (line == null)
            return new FrostChatLineState(FrostChatLineTone.Say, string.Empty, string.Empty);

        if (line.Kind == ClientChatLineKind.System)
            return new FrostChatLineState(FrostChatLineTone.System, FrostText.ChatSystemPrefix, line.Text ?? string.Empty);

        if (line.Kind == ClientChatLineKind.Activity)
            return new FrostChatLineState(FrostChatLineTone.Activity, FrostText.ChatActivityPrefix, line.Text ?? string.Empty);

        FrostChatLineTone tone = line.Channel switch
        {
            ClientChatChannel.Party => FrostChatLineTone.Party,
            ClientChatChannel.Global => FrostChatLineTone.Global,
            _ => FrostChatLineTone.Say,
        };

        string sender = ResolveSenderName(line.SenderDisplayName);
        string prefix = line.Channel == ClientChatChannel.Say && !string.IsNullOrEmpty(line.ZoneName)
            ? $"[{DescribeChannel(line.Channel)}] {sender}@{line.ZoneName}: "
            : $"[{DescribeChannel(line.Channel)}] {sender}: ";
        return new FrostChatLineState(tone, prefix, line.Text ?? string.Empty);
    }

    /// <summary>フィルタ後の表示行一覧を作る。</summary>
    public static List<FrostChatLineState> BuildVisibleLines(IReadOnlyList<ClientChatLine> lines, int filterIndex)
    {
        var result = new List<FrostChatLineState>();
        if (lines == null)
            return result;

        for (int i = 0; i < lines.Count; i++)
        {
            ClientChatLine line = lines[i];
            if (line != null && ShouldDisplayLine(line.Kind, filterIndex))
                result.Add(BuildLine(line));
        }

        return result;
    }

    /// <summary>最新の周囲チャットに含まれるゾーン名を返す。無ければ空文字。</summary>
    public static string LatestZoneName(IReadOnlyList<ClientChatLine> lines)
    {
        if (lines == null)
            return string.Empty;

        for (int i = lines.Count - 1; i >= 0; i--)
        {
            ClientChatLine line = lines[i];
            if (line != null && line.Kind == ClientChatLineKind.Chat &&
                line.Channel == ClientChatChannel.Say && !string.IsNullOrEmpty(line.ZoneName))
                return line.ZoneName;
        }

        return string.Empty;
    }
}
