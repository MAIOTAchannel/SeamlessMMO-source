using LiteNetLib;

/// <summary>
/// 通常 progress の canonical state を live UI へ触れずに検証する共通境界。
/// packet handler は現在 peer に束縛された stage にだけ書き込み、Client が terminal / accepted
/// を検証した後にまとめて commit する。
/// </summary>
public interface IClientProgressStateStage
{
    void BeginProgressStage(NetPeer peer, int generation, bool fullSnapshot);
    void DiscardProgressStage();
    bool ValidateProgressStage(bool fullSnapshot, out string error);
    bool HasStagedDomain(string domain);
    /// <summary>現在の batch で受信した canonical packet 数を返します。</summary>
    int GetStagedCount(string packetKind);
}

/// <summary>Gateway の canonical progress-state batch にだけ含まれる state packet の marker。</summary>
public interface IClientProgressStatePacket { }
public interface IClientInventoryProgressStatePacket : IClientProgressStatePacket { }
public interface IClientStatusProgressStatePacket : IClientProgressStatePacket { }
public interface IClientQuestProgressStatePacket : IClientProgressStatePacket { }
public interface IClientSkillProgressStatePacket : IClientProgressStatePacket { }
