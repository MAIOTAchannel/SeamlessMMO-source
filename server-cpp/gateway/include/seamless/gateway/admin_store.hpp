/**
 * @file
 * @brief 管理者向けワールドストア（永続ディレクトリ上のワールド文書）と、管理API用JSONユーティリティ。
 */
#pragma once

#include <boost/json.hpp>
#include <filesystem>
#include <optional>
#include <seamless/common/auth_token.hpp>
#include <seamless/gameshared/contracts.hpp>

namespace seamless::gateway {
class Clock;
class Entropy;

/**
 * @brief エントロピー源から GUID を生成し、ハイフンを除いた文字列で返す。
 * @param entropy 乱数供給源
 */
std::string admin_guid(Entropy &);
/** @brief 時刻を Unix エポックからのミリ秒（切り捨て）へ変換する。 */
std::int64_t admin_unix_ms(common::AuthTime);
/**
 * @brief JSON 文字列をオブジェクトとして解析する（最大深度64、数値は precise モード）。
 * @return 解析成功かつ最上位がオブジェクトのときその値。構文エラーやオブジェクト以外は std::nullopt
 */
std::optional<boost::json::object> admin_parse(std::string_view);
/** @brief JSON 値をシリアライズして文字列にする。 */
std::string admin_json(const boost::json::value &);
/**
 * @brief JSON オブジェクトを管理者のプレイヤー転送リクエストへデコードする。
 * @param[out] out デコード結果
 * @return デコードに成功したら true
 */
bool admin_decode(const boost::json::object &, gameshared::AdminTransferPlayerRequest &);

/** @brief AdminStore の処理結果。 */
struct AdminStoreResponse {
    /** error/message はエラー時のコードと文言、world は対象ワールドID。 */
    std::string error, message, world;
    /** 対象ワールドの改訂番号。該当なしの場合は -1。 */
    std::int64_t revision{-1};
    /** 応答本文（JSON 文字列）。 */
    std::string payload;
};

/**
 * @brief ワールド文書とビルドジョブを永続ディレクトリで管理する管理者用ストア。
 * @note ワールド保存先ディレクトリ(worlds_)は絶対パスに正規化され、存在しなければ作成される。
 */
class AdminStore {
    std::filesystem::path worlds_, jobs_; ///< ワールド文書 / ジョブの保存先ディレクトリ

public:
    /**
     * @brief ストアを構築する。
     * @param worlds ワールド保存ディレクトリ（空白のみは不可）
     * @param jobs ビルドジョブ用ディレクトリ
     * @throws std::invalid_argument worlds が空・空白のみ、または書き込み可能でない場合など
     */
    AdminStore(std::string_view worlds, std::string_view jobs);
    /**
     * @brief 管理操作（ワールド一覧・メタデータ取得など）を処理して応答を返す。
     * @param operation 管理操作の種別
     * @param payload 操作ごとのJSONペイロード
     * @return 処理結果。失敗時は AdminStoreResponse::error / message に理由が入る
     */
    AdminStoreResponse request(Clock &, Entropy &, gameshared::AdminOperation, std::string_view);
    /**
     * @brief ゾーンから受け取ったスナップショットをワールド文書として保存する。
     * @param request_id 管理リクエストの識別子
     * @param zone スナップショット送信元ゾーン名
     * @param request 元の管理リクエスト本文
     * @param world 対象ワールドID
     * @param source_revision スナップショット取得元の改訂番号
     * @param snapshot スナップショット本体
     */
    AdminStoreResponse save_snapshot(Clock &, Entropy &, const std::string &request_id,
        const std::string &zone, std::string_view request, const std::string &world,
        std::int64_t source_revision, std::string_view snapshot);
};
}
