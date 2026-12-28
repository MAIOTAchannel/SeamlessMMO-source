/**
 * @file
 * @brief ゲートウェイの起動設定（環境変数から読み取る Options）。
 */
#pragma once
#include <chrono>
#include <cstdint>
#include <functional>
#include <optional>
#include <string>
namespace seamless::gateway {
/** @brief 環境変数を引く関数型。名前に対し値があれば返し、無ければ std::nullopt を返す。 */
using Environment = std::function<std::optional<std::string>(const char *)>;
/**
 * @brief 環境変数から読み取った起動設定。
 * @note 時間系メンバは型（chrono）で単位を表す。read_options() が値を検証して設定する。
 */
struct Options {
    std::string key, initial_zone, auth_secret, server_secret, progress_address, progress_secret; ///< key=GATEWAY_CONNECTION_KEY, initial_zone=初期ゾーン名, 以降は各種シークレット(認証/サーバー間/Progressサービス), progress_address=Progressサービスのオリジン
    std::string lease_validator_secret, handoff_secret, redis_connection, redis_prefix, zone_manager_address; ///< リース検証・ハンドオフ用シークレット、Redis接続/プレフィックス、ZoneManagerアドレス
    std::string admin_world_store, admin_build_queue, admin_user_ids, gateway_id; ///< 管理者ワールドストア / ビルドキュー / 管理者ユーザーID / ゲートウェイID
    std::string quest_catalog, item_catalog, skill_catalog; ///< クエスト / アイテム / スキル各カタログのパス
    int max_placements{}, max_zones{}; ///< 最大アクティブ配置数 / 最大登録ゾーン数
    std::optional<unsigned> progress_placement_limit; ///< GATEWAY_PROGRESS_PLACEMENT_LIMIT の上書き値
    unsigned effective_progress_placement_limit() const;
    bool allow_dev_token{}, starter_town_diagnostics{}, enable_test_commands{}; ///< 開発用トークン許可 / スタータータウン診断 / テストコマンド有効化
    std::chrono::seconds request_timeout{}, client_queue_timeout{}, coordinator_queue_timeout{}; ///< Progress要求 / クライアント側キュー / コーディネータ側キューの各タイムアウト
    std::chrono::seconds progress_poll_client_queue_timeout{1}; ///< 背景 Progress ポーリングのクライアント側キュータイムアウト（秒、既定1秒）
    std::chrono::seconds progress_poll_failure_grace{30}; ///< 背景 Progress ポーリング一時失敗時の切断猶予時間（秒、既定30秒）
    std::chrono::seconds progress_poll_interval{2}; ///< 背景 Progress ポーリング間隔（秒、既定2秒）
    unsigned progress_http_concurrency{16}, progress_http_waiting{32}; ///< Progress HTTP 同時実行数 / 待列上限
    unsigned progress_poll_http_concurrency{8}, progress_poll_http_waiting{32}; ///< 背景ポーリング用 Progress HTTP 同時実行数 / 待列上限
    // Set only by GATEWAY_GHOST_TRANSPORT=direct. For deployments with exactly one Gateway: never with replicas > 1.
    bool ghost_transport_direct{}; ///< ゴースト中継で Redis Stream を通さず直接転送する（既定 false = redis）
    std::uint16_t client_port{}, zone_port{}, metrics_port{}; ///< クライアント用UDP / ゾーン用UDP / メトリクス用の各ポート
    std::chrono::milliseconds sleep{}; ///< メインループのスリープ時間(ms)
    std::chrono::duration<std::int64_t, std::ratio<1, 10000000>> lease{std::chrono::seconds(30)}; ///< セッションリース期間（100ns単位の tick、既定30秒）
    /** @brief リース更新間隔。リース期間の約1/3（切り上げ側に +1 して 3 で割った値）。 */
    auto renew_interval() const { return decltype(lease){(lease.count() + 1) / 3}; }
    /** @brief アドミッション用リース期間。リース期間の1/2。 */
    auto admission_lease() const { return lease / 2; }
};
/**
 * @brief 環境変数から Options を読み取り、検証して返す。
 * @param env 環境変数の取得関数
 * @return 検証済みの Options
 * @throws std::invalid_argument 必須設定の欠落や範囲外の値など、検証に失敗した場合
 * @throws GatewaySecurityConfigurationError ハンドオフ秘密が要件を満たさない場合
 */
Options read_options(const Environment &);
} // namespace seamless::gateway
