using Seamless.Trading;
using Seamless.Progression;

namespace Seamless.Progress;

internal static class InputRules
{
    internal static bool IsUserId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
    internal static bool IsSessionId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256;
    internal static bool IsTradeId(string? value) => Guid.TryParse(value, out _);
    internal static bool IsKillReward(KillRewardRequest? request) =>
        request is not null && request.ProtocolVersion == ProgressOptions.ProtocolVersion &&
        Guid.TryParse(request.EventId, out _) && IsUserId(request.UserId) &&
        request.SessionEpoch > 0 && !string.IsNullOrWhiteSpace(request.EnemyId) &&
        request.EnemyId.Length <= 128;

    internal static string? Validate(TradeRequest request)
    {
        if (request.Lines is null) return "InvalidInput";
        if (request.ProtocolVersion != ProgressOptions.ProtocolVersion) return "ProtocolMismatch";
        if (request.Operation is not ("CreateTrade" or "UpdateOffer" or "AcceptOffer" or "CancelTrade" or "GetTrade" or "GetPlayer" or "GetActiveTrade" or "GetCommandResult" or "GetOrOpenCommandEpoch" or "ReadOutbox" or "AckOutbox")) return "InvalidInput";
        if (request.Operation is "CreateTrade" && !IsUserId(request.PeerUserId)) return "InvalidInput";
        if (request.Operation is "UpdateOffer" or "AcceptOffer" or "CancelTrade" or "GetTrade")
            if (!IsTradeId(request.TradeId)) return "InvalidInput";
        if (request.Operation == "UpdateOffer")
        {
            if (request.Gold < 0 || request.Gold > ProgressOptions.MaxGold || request.Lines.Length > 8) return "InvalidInput";
            var stackIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (TradeLine? line in request.Lines)
                if (line is null || !Guid.TryParse(line.StackId, out _) || line.Quantity < 1 || line.Quantity > ProgressOptions.PotionMaxStack || !stackIds.Add(line.StackId)) return "InvalidInput";
        }
        if (request.Operation == "AcceptOffer" && (request.OfferVersion < 0 || string.IsNullOrWhiteSpace(request.OfferHash) || request.OfferHash.Length > 128)) return "InvalidInput";
        if (request.Operation == "GetCommandResult" && (request.CommandEpoch < 1 || request.Sequence < 1)) return "InvalidInput";
        if (request.Operation == "AckOutbox" && !Guid.TryParse(request.EventId, out _)) return "InvalidInput";
        if (IsMutation(request.Operation) && (request.CommandEpoch < 1 || request.Sequence < 1)) return "InvalidInput";
        return null;
    }

    internal static bool IsMutation(string operation) => operation is "CreateTrade" or "UpdateOffer" or "AcceptOffer" or "CancelTrade";
}
