using System;
using System.IO;
using System.Linq;
using UnityEngine;

/// <summary>使い捨て2クライアント実証。通常の認証・取引APIを通し、正本応答だけを検証する。</summary>
public sealed class TradeProofDemoRunner : MonoBehaviour
{
    private Client _client;
    private TradeClientSystem _trade;
    private string _role;
    private string _directory;
    private string _peer;
    private float _deadline;
    private float _nextAction;
    private bool _finished;
    private bool _created;
    private string _outcome = "running";

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Install()
    {
        if (!TradeProofMode.IsEnabled() ||
            !Environment.GetCommandLineArgs().Contains("-tradeProofDemo") ||
            FindFirstObjectByType<TradeProofDemoRunner>() != null)
            return;
        var host = new GameObject(nameof(TradeProofDemoRunner));
        DontDestroyOnLoad(host);
        host.AddComponent<TradeProofDemoRunner>();
    }

    private async void Start()
    {
        _role = Environment.GetEnvironmentVariable("TRADE_DEMO_ROLE");
        _directory = Environment.GetEnvironmentVariable("TRADE_DEMO_DIRECTORY");
        if ((_role != "A" && _role != "B") || string.IsNullOrEmpty(_directory) || !Directory.Exists(_directory))
        {
            Debug.LogError("Trade demo requires role A/B and an existing result directory.");
            enabled = false;
            return;
        }
        Application.runInBackground = true;
        Application.targetFrameRate = 30;
        _deadline = Time.realtimeSinceStartup + 120f;
        try
        {
            _client = FindFirstObjectByType<Client>() ?? gameObject.AddComponent<Client>();
            _trade = _client.GetComponent<TradeClientSystem>();
            // 秘密値はコマンドライン・ファイル・ログへ渡さず、この登録呼出だけで使用する。
            var result = await _client.StartSessionAsync("demo" + _role + Guid.NewGuid().ToString("N").Substring(0, 12),
                Guid.NewGuid().ToString("N") + "Aa1!", Client.SessionStartMode.Register);
            if (this == null) return;
            if (!result.Success) { Finish(false, "Authentication or session failed"); return; }
            FrontendBlocking.DismissForAuthenticatedTradeProof();
            _client.GetComponent<TradeProofOverlay>()?.ShowAuthenticatedDemo();
            File.WriteAllText(Path.Combine(_directory, _role + ".user"), _client.AuthenticatedUserId);
        }
        catch (Exception exception)
        {
            Finish(false, exception.GetType().Name);
        }
    }

    private void Update()
    {
        if (_finished || _directory == null) return;
        if (Time.realtimeSinceStartup > _deadline) { Finish(false, "Timed out"); return; }
        if (_trade == null || !_client.IsConnected || Time.realtimeSinceStartup < _nextAction) return;
        _nextAction = Time.realtimeSinceStartup + 0.2f;
        try
        {
            TradeClientState state = _trade.State;
            if (state.Player == null || state.CommandEpoch == 0 || state.HasPendingRequest) return;
            if (_peer == null)
            {
                string path = Path.Combine(_directory, (_role == "A" ? "B" : "A") + ".user");
                if (!File.Exists(path)) return;
                _peer = File.ReadAllText(path).Trim();
                if (_peer.Length != 32) { _peer = null; return; }
            }
            TradeView trade = state.Trade;
            if (trade == null)
            {
                if (_role == "A" && !_created && _trade.RequestCreate(_peer, out _)) _created = true;
                return;
            }
            if (trade.State == "Completed")
            {
                long quantity = state.Player.Stacks.Where(s => s.ItemId == "potion_small").Sum(s => s.Quantity);
                if (state.Player.Gold == (_role == "A" ? 130 : 70) && quantity == (_role == "A" ? 3 : 7))
                    Finish(true, "Committed assets verified");
                return;
            }
            if (trade.State != "Open") { Finish(false, "Unexpected terminal trade state"); return; }
            bool isA = state.Player.UserId == trade.UserA;
            TradeLine[] ownLines = isA ? trade.LinesA : trade.LinesB;
            long ownGold = isA ? trade.GoldA : trade.GoldB;
            bool ownAccepted = isA ? trade.AcceptedA : trade.AcceptedB;
            if (_role == "A" && (ownLines.Length != 1 || ownLines[0].Quantity != 2))
            {
                TradeStack stack = state.Player.Stacks.Single(s => s.ItemId == "potion_small");
                _trade.RequestUpdateOffer(0, new[] { new TradeLine { StackId = stack.StackId, Quantity = 2 } }, out _);
                return;
            }
            if (_role == "B" && ownGold != 30)
            {
                _trade.RequestUpdateOffer(30, Array.Empty<TradeLine>(), out _);
                return;
            }
            if (trade.GoldB == 30 && trade.LinesA.Length == 1 && trade.LinesA[0].Quantity == 2 && !ownAccepted)
                _trade.RequestAccept(out _);
        }
        catch (Exception exception) { Finish(false, exception.GetType().Name); }
    }

    private void Finish(bool passed, string reason)
    {
        _finished = true;
        _outcome = passed ? "PASS" : "FAIL";
        string result = $"{(passed ? "PASS" : "FAIL")} role={_role} {reason}";
        Debug.Log("[TradeProofDemo] " + result);
        if (!string.IsNullOrEmpty(_directory))
            File.WriteAllText(Path.Combine(_directory, _role + ".result"), result);
    }

    private void OnGUI()
    {
        GUI.Label(new Rect(20, Screen.height - 55, 850, 50),
            $"Trade demo {_role}: {_outcome} | Gold {_trade?.State.Player?.Gold} | F8: authoritative trade and assets");
    }
}
