namespace Seamless.Progress;

internal enum ProgressRuntimeMode { IsolatedProof, Canonical }

internal static class ProgressRuntimeSettings
{
    internal static bool TryParse(string? mode, string? rewardProof, out ProgressRuntimeMode runtimeMode, out bool enableRewardProof)
    {
        runtimeMode = ProgressRuntimeMode.Canonical;
        enableRewardProof = false;
        if (mode is not ("IsolatedProof" or "Canonical") || rewardProof is not (null or "true" or "false")) return false;
        runtimeMode = mode == "Canonical" ? ProgressRuntimeMode.Canonical : ProgressRuntimeMode.IsolatedProof;
        if (runtimeMode == ProgressRuntimeMode.Canonical && rewardProof is not null) return false;
        enableRewardProof = rewardProof == "true";
        return true;
    }
}
