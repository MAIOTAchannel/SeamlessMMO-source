using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>F8 で開く、取引実証専用のランタイム操作画面です。</summary>
public sealed class TradeProofOverlay : MonoBehaviour
{
    private const string PointerKey = "TradeProofOverlay";
    private readonly string[] _stackIds = new string[TradeClientState.MaxOfferLines];
    private readonly string[] _quantities = new string[TradeClientState.MaxOfferLines];
    private TradeClientSystem _system;
    private Rect _window = new(24f, 24f, 760f, 780f);
    private Vector2 _scroll;
    private bool _visible;
    private string _peerUserId = string.Empty;
    private string _gold = "0";
    private string _inputError = string.Empty;
    private string _reloginUserId = string.Empty;
    private string _reloginPassword = string.Empty;

    private void Awake() => _system = GetComponent<TradeClientSystem>();

    /// <summary>自動実証の認証完了後に、確定応答を観察する画面を開きます。</summary>
    public void ShowAuthenticatedDemo()
    {
        Client client = GetComponent<Client>();
        if (client == null || !client.TradeProofEnabled || client.CurrentSessionState != Client.SessionState.Connected)
            return;
        _visible = true;
        HudInputGate.SetPointerRequired(PointerKey, true);
    }

    private void Update()
    {
        if (Keyboard.current == null || !Keyboard.current.f8Key.wasPressedThisFrame || HudInputGate.IsComposingText)
            return;

        _visible = !_visible;
        HudInputGate.SetPointerRequired(PointerKey, _visible);
    }

    private void OnDestroy() => HudInputGate.SetPointerRequired(PointerKey, false);

    private void OnGUI()
    {
        if (!_visible || _system == null)
            return;

        _window = GUI.Window(GetInstanceID(), _window, DrawWindow, "取引実証 (F8 で閉じる)");
    }

    private void DrawWindow(int _)
    {
        TradeClientState state = _system.State;
        TradePlayer player = state.Player;
        GUILayout.Label($"接続: {DescribeConnection()}    User ID: {player?.UserId ?? GetComponent<Client>()?.AuthenticatedUserId ?? "未確定"}");
        GUILayout.Label($"Command epoch: {state.CommandEpoch}    次 sequence: {state.NextSequence}    保留変更: {(state.HasPendingMutation ? "あり" : "なし")}");
        GUILayout.Label($"状態: {state.Status}");
        if (state.RequiresRelogin)
        {
            GUILayout.Label("この接続は失効しました。元の本人 token で接続を作り直し、未解決コマンドの結果を照会します。");
            if (GUILayout.Button("本人として再接続して結果を復元", GUILayout.Width(290f)))
            {
                if (_system.RequestSessionRecovery(out string recoveryError))
                    _inputError = string.Empty;
                else
                    _inputError = recoveryError;
            }

            Client client = GetComponent<Client>();
            if (client != null && client.CurrentSessionState == Client.SessionState.Failed)
            {
                GUILayout.Label("認証 token が失効している場合は、本人の認証情報で再ログインしてください。");
                GUILayout.BeginHorizontal();
                _reloginUserId = GUILayout.TextField(_reloginUserId, 128, GUILayout.Width(180f));
                _reloginPassword = GUILayout.PasswordField(_reloginPassword, '*', 128, GUILayout.Width(180f));
                if (GUILayout.Button("本人として再認証", GUILayout.Width(130f)))
                {
                    string password = _reloginPassword;
                    _reloginPassword = string.Empty;
                    if (_system.RequestCredentialRecovery(_reloginUserId, password, out string credentialError))
                        _inputError = string.Empty;
                    else
                        _inputError = credentialError;
                }
                GUILayout.EndHorizontal();
            }
        }
        else if (state.NeedsCommandEpochRefresh)
        {
            GUILayout.Label("未実行が確認されました。現在のコマンド世代を取得しています。");
        }
        if (!string.IsNullOrEmpty(_inputError))
            GUILayout.Label(_inputError);

        _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.Height(625f));
        DrawTrade(state, player);
        DrawOfferInputs(player);
        DrawOwnAssets(player);
        GUILayout.EndScrollView();
        GUI.DragWindow(new Rect(0f, 0f, _window.width, 24f));
    }

    private void DrawTrade(TradeClientState state, TradePlayer player)
    {
        TradeView trade = state.Trade;
        if (trade == null)
        {
            GUILayout.Label("Open 取引なし。まず相手の User ID だけで空取引を作成し、次に提示を更新します。");
            return;
        }

        GUILayout.Label($"取引: {trade.TradeId} / {trade.State} / revision {trade.Revision} / offer {trade.OfferVersion}");
        GUILayout.Label($"参加者: {trade.UserA} ↔ {trade.UserB}");
        bool ownA = string.Equals(player?.UserId, trade.UserA, StringComparison.Ordinal);
        long ownGold = ownA ? trade.GoldA : trade.GoldB;
        long otherGold = ownA ? trade.GoldB : trade.GoldA;
        TradeLine[] ownLines = ownA ? trade.LinesA : trade.LinesB;
        TradeLine[] otherLines = ownA ? trade.LinesB : trade.LinesA;
        bool ownAccepted = ownA ? trade.AcceptedA : trade.AcceptedB;
        bool otherAccepted = ownA ? trade.AcceptedB : trade.AcceptedA;
        GUILayout.Label($"自分の正本提示: Gold {ownGold} / 承諾 {ownAccepted}");
        DrawLines("自分の正本明細", ownLines);
        GUILayout.Label($"相手の正本提示: Gold {otherGold} / 承諾 {otherAccepted}");
        DrawLines("相手の正本明細", otherLines);

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("提示を更新"))
            SubmitOffer();
        if (GUILayout.Button("承諾"))
            SubmitAccept();
        if (GUILayout.Button("取消"))
            SubmitCancel();
        GUILayout.EndHorizontal();
    }

    private void DrawOfferInputs(TradePlayer player)
    {
        GUILayout.Space(8f);
        GUILayout.Label("自分の提示更新（CreateTrade は空取引です。最大 8 明細、空行は送信しません）");
        GUILayout.BeginHorizontal();
        GUILayout.Label("相手 User ID", GUILayout.Width(110f));
        _peerUserId = GUILayout.TextField(_peerUserId, 128, GUILayout.Width(260f));
        GUILayout.Label("Gold", GUILayout.Width(40f));
        _gold = GUILayout.TextField(_gold, 19, GUILayout.Width(145f));
        if (GUILayout.Button("空取引を作成", GUILayout.Width(130f)))
            SubmitCreate();
        GUILayout.EndHorizontal();

        for (int i = 0; i < TradeClientState.MaxOfferLines; i++)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{i + 1}", GUILayout.Width(24f));
            _stackIds[i] = GUILayout.TextField(_stackIds[i] ?? string.Empty, 128, GUILayout.Width(400f));
            _quantities[i] = GUILayout.TextField(_quantities[i] ?? string.Empty, 19, GUILayout.Width(145f));
            GUILayout.EndHorizontal();
        }
    }

    private static void DrawOwnAssets(TradePlayer player)
    {
        GUILayout.Space(8f);
        GUILayout.Label(player == null ? "本人資産を待機中" : $"本人の正本資産: revision {player.Revision}, Gold {player.Gold}");
        if (player?.Stacks == null)
            return;

        foreach (TradeStack stack in player.Stacks)
        {
            if (stack == null)
                continue;
            GUILayout.Label($"slot {stack.Slot}: {stack.ItemId}  qty {stack.Quantity}/{stack.MaxStack}  tradable {stack.Tradable}  id {stack.StackId}");
        }
    }

    private static void DrawLines(string heading, TradeLine[] lines)
    {
        if (lines == null || lines.Length == 0)
        {
            GUILayout.Label($"{heading}: なし");
            return;
        }

        foreach (TradeLine line in lines)
            GUILayout.Label($"{heading}: {line.StackId} × {line.Quantity}");
    }

    private void SubmitOffer()
    {
        if (!TradeClientState.TryParseNonNegativeLong(_gold, TradeClientState.MaxGoldOffer, out long gold))
        {
            _inputError = "Gold は 0 ～ 1,000,000,000 の整数にしてください。";
            return;
        }

        if (!TryReadLines(out TradeLine[] lines))
            return;

        bool sent = _system.RequestUpdateOffer(gold, lines, out _inputError);
        if (sent)
            _inputError = string.Empty;
    }

    private void SubmitCreate()
    {
        if (_system.RequestCreate(_peerUserId, out _inputError))
            _inputError = string.Empty;
    }

    private void SubmitAccept()
    {
        if (_system.RequestAccept(out _inputError))
            _inputError = string.Empty;
    }

    private void SubmitCancel()
    {
        if (_system.RequestCancel(out _inputError))
            _inputError = string.Empty;
    }

    private bool TryReadLines(out TradeLine[] lines)
    {
        var result = new List<TradeLine>();
        for (int i = 0; i < TradeClientState.MaxOfferLines; i++)
        {
            string stackId = _stackIds[i]?.Trim() ?? string.Empty;
            string quantity = _quantities[i]?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(stackId) && string.IsNullOrEmpty(quantity))
                continue;
            if (string.IsNullOrEmpty(stackId) || !TradeClientState.TryParsePositiveLong(quantity, long.MaxValue, out long parsed))
            {
                _inputError = $"明細 {i + 1} の Stack ID と数量を確認してください。";
                lines = null;
                return false;
            }

            result.Add(new TradeLine { StackId = stackId, Quantity = parsed });
        }

        lines = result.ToArray();
        return true;
    }

    private string DescribeConnection()
    {
        Client client = GetComponent<Client>();
        return client != null && client.IsConnected ? $"Gateway 接続中 ({client.SessionId})" : "Gateway 未接続";
    }
}
