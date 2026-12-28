using UnityEngine;

/// <summary>ゲームシーンが初回シーンでなくても、Client付随機能を同じ構成で取り付ける。</summary>
public static class ClientRuntimeFeatureInstaller
{
    public static void Install(Client client)
    {
        if (client == null)
            return;

        GameObject host = client.gameObject;
        if (client.TradeProofEnabled)
        {
            // proof Gateway は zone/既存進行 packet を受理しない。既存 HUD・progress system を
            // 取り付けないことで、旧 UI が成功表示や旧 packet を発生させないよう分離する。
            Ensure<TradeClientSystem>(host);
            Ensure<TradeProofOverlay>(host);
            return;
        }

        Ensure<ClientCombatSystem>(host);
        Ensure<ClientInventorySystem>(host);
        Ensure<ClientFriendSystem>(host);
        Ensure<ClientGuildSystem>(host);
        Ensure<ClientChatSystem>(host);
        Ensure<ClientPartySystem>(host);
        Ensure<ClientQuestSystem>(host);
        Ensure<ClientSkillSystem>(host);
        Ensure<ClientStatusSystem>(host);
        Ensure<ClientSettingsService>(host);
        Ensure<WorldInteractionPresenter>(host);

        // タイトルが作った常駐ルートがあればそれを使う（ゲームシーンのロードで消えないため）。
        if (FrostUiRoot.Instance == null)
            Ensure<FrostUiRoot>(host);

        InstallFrostPresenters(host);
    }

    /// <summary>Frost モードで HUD・ワールド・メニュー UI のプレゼンターを取り付ける。旧 UI のプレゼンターは取り付けない。</summary>
    private static void InstallFrostPresenters(GameObject host)
    {
        Ensure<FrostStatusHudPresenter>(host);
        Ensure<FrostSkillBarHudPresenter>(host);
        Ensure<FrostPartyHudPresenter>(host);
        Ensure<FrostChatHudPresenter>(host);
        Ensure<FrostQuestHudPresenter>(host);
        Ensure<FrostGatherPromptPresenter>(host);
        Ensure<FrostDiagnosticsHudPresenter>(host);
        Ensure<FrostWorldOverlayPresenter>(host);
        Ensure<FrostCharacterPage>(host);
        Ensure<FrostBagPage>(host);
        Ensure<FrostQuestPage>(host);
        Ensure<FrostPartyPage>(host);
        Ensure<FrostFriendPage>(host);
        Ensure<FrostGuildPage>(host);
        Ensure<FrostSkillTreePage>(host);
        Ensure<FrostSkillLoadoutPage>(host);
        Ensure<FrostCompendiumPage>(host);
        Ensure<FrostHudLayoutEditorPage>(host);
        Ensure<FrostSettingsPage>(host);
        Ensure<FrostMenuShellPresenter>(host);
        Ensure<FrostShopOverlayPresenter>(host);
        Ensure<FrostConfirmDialog>(host);
    }

    private static void Ensure<T>(GameObject host) where T : Component
    {
        if (host.GetComponent<T>() == null)
            host.AddComponent<T>();
    }
}
