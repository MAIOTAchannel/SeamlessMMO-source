using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace GatewayServer
{
    /// <summary>
    /// 起動時設定の不備を示します。Gateway は外部公開前にこの例外で必ず停止します。
    /// </summary>
    internal sealed class GatewaySecurityConfigurationException : Exception
    {
        public GatewaySecurityConfigurationException(string message) : base(message) { }
    }

    internal enum GatewayProgressMode
    {
        Remote,
    }

    /// <summary>remote-progress が raw token を保持せずに使う、署名済み v3 claim の最小集合です。</summary>
    internal readonly record struct RemoteProgressAuthMetadata(string UserId, string AuthSessionId, string DisplayName);

    /// <summary>
    /// Gateway の認証・サーバー間シークレットに関する起動時設定
    /// （docs/system-gap-analysis.md 3.1）。
    ///
    /// 設計方針:
    ///   - 開発用フォールバック（固定トークン "dev-token"）は既定で無効。
    ///     明示的に <c>GATEWAY_ALLOW_DEV_TOKEN=true</c> かつ Development 環境のときだけ有効になる。
    ///   - 本番相当の環境（Development 以外）では、リポジトリに書かれた既定シークレットを
    ///     ひとつでも使っていると起動を拒否する。イメージやマニフェストへ実シークレットを
    ///     焼き込まず、Secret 経由の環境変数だけで供給させるため。
    ///   - シークレット比較は長さ非依存の固定時間比較で行う。
    /// </summary>
    internal sealed class GatewaySecurityOptions
    {
        /// <summary>リポジトリに書かれた開発用の既定値。本番環境では受け付けない。</summary>
        public const string DevAuthTokenSecret = "SomeAuthTokenSecret";
        public const string DevServerSecret = "SomeServerSecret";
        public const string DevConnectionKey = "SomeConnectionKey";

        /// <summary>Bot スウォーム・ローカル検証用の固定トークン。</summary>
        public const string DevFallbackToken = "dev-token";

        /// <summary>この値のときだけ開発用の既定値と開発用トークンを許可する。</summary>
        public const string DevelopmentEnvironmentName = "Development";

        private GatewaySecurityOptions(
            string environmentName,
            string authTokenSecret,
            string serverSecret,
            string connectionKey,
            bool allowDevTokenFallback,
            GatewayProgressMode progressMode,
            Uri? progressServiceAddress,
            string? progressServiceSecret,
            string? zoneOutboxLeaseValidatorSecret,
            string? zoneTransferHandoffSecret)
        {
            EnvironmentName = environmentName;
            AuthTokenSecret = authTokenSecret;
            ServerSecret = serverSecret;
            ConnectionKey = connectionKey;
            AllowDevTokenFallback = allowDevTokenFallback;
            ProgressMode = progressMode;
            ProgressServiceAddress = progressServiceAddress;
            ProgressServiceSecret = progressServiceSecret;
            ZoneOutboxLeaseValidatorSecret = zoneOutboxLeaseValidatorSecret;
            ZoneTransferHandoffSecret = zoneTransferHandoffSecret;
        }

        /// <summary>実行環境名（<c>GATEWAY_ENVIRONMENT</c> / <c>DOTNET_ENVIRONMENT</c>）。</summary>
        public string EnvironmentName { get; }

        /// <summary>AuthServer と共有するトークン署名秘密。</summary>
        public string AuthTokenSecret { get; }

        /// <summary>Zone サーバーとの相互認証に使うサーバー間シークレット。</summary>
        public string ServerSecret { get; }

        /// <summary>LiteNetLib の接続キー。</summary>
        public string ConnectionKey { get; }

        /// <summary>固定トークン "dev-token" を受理するか。</summary>
        public bool AllowDevTokenFallback { get; }

        /// <summary>remote は明示指定だけで選ばれ、旧 TradeProof の address 判定より優先する。</summary>
        public GatewayProgressMode ProgressMode { get; }

        /// <summary>remote mode 用に検証済みの Progress origin。remote 以外では null。</summary>
        public Uri? ProgressServiceAddress { get; }

        /// <summary>remote mode 用のサービス間 secret。ログへ出してはならない。</summary>
        public string? ProgressServiceSecret { get; }

        /// <summary>ZoneManager の outbox lease validator 専用 credential。Progress 等の secret を再利用しない。</summary>
        public string? ZoneOutboxLeaseValidatorSecret { get; }

        /// <summary>Remote V2 transfer artifact/control HMAC only. It must not reuse any other service credential.</summary>
        public string? ZoneTransferHandoffSecret { get; }

        /// <summary>
        /// プロセスの環境変数から設定を組み立てます。
        /// </summary>
        public static GatewaySecurityOptions FromEnvironment()
            => FromEnvironment(Environment.GetEnvironmentVariable);

        /// <summary>
        /// 任意の環境変数リーダーから設定を組み立てます（テスト用）。
        /// </summary>
        /// <param name="read">環境変数名から値を返す関数。未設定は <c>null</c>。</param>
        /// <returns>検証済みの設定。</returns>
        /// <exception cref="GatewaySecurityConfigurationException">
        /// 本番相当の環境で開発用の既定値・開発用トークンが使われている場合。
        /// </exception>
        public static GatewaySecurityOptions FromEnvironment(Func<string, string?> read)
        {
            if (read is null) throw new ArgumentNullException(nameof(read));

            string environmentName = FirstNonEmpty(
                read("GATEWAY_ENVIRONMENT"),
                read("DOTNET_ENVIRONMENT"),
                read("ASPNETCORE_ENVIRONMENT"))
                ?? "Production";

            bool isDevelopment =
                string.Equals(environmentName, DevelopmentEnvironmentName, StringComparison.OrdinalIgnoreCase);

            string authTokenSecret = FirstNonEmpty(read("AUTH_TOKEN_SECRET")) ?? DevAuthTokenSecret;
            string serverSecret = FirstNonEmpty(read("GATEWAY_SERVER_SECRET")) ?? DevServerSecret;
            string connectionKey = FirstNonEmpty(read("GATEWAY_CONNECTION_KEY")) ?? DevConnectionKey;
            bool devTokenRequested = ParseBoolean(read("GATEWAY_ALLOW_DEV_TOKEN"));
            GatewayProgressMode progressMode = ParseProgressMode(read("GATEWAY_PROGRESS_MODE"));
            Uri? progressServiceAddress = null;
            string? progressServiceSecret = null;
            string? zoneOutboxLeaseValidatorSecret = null;
            string? zoneTransferHandoffSecret = null;
            if (progressMode == GatewayProgressMode.Remote)
            {
                progressServiceAddress = ParseProgressAddress(read("PROGRESS_SERVICE_ADDRESS"));
                progressServiceSecret = FirstNonEmpty(read("PROGRESS_SERVICE_SECRET"));
                if (string.IsNullOrWhiteSpace(progressServiceSecret))
                    throw new GatewaySecurityConfigurationException("remote progress には PROGRESS_SERVICE_SECRET が必要です。");
                zoneOutboxLeaseValidatorSecret = FirstNonEmpty(read("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"));
                if (string.IsNullOrWhiteSpace(zoneOutboxLeaseValidatorSecret))
                    throw new GatewaySecurityConfigurationException("remote progress には ZONE_OUTBOX_LEASE_VALIDATOR_SECRET が必要です。");
                if (FixedTimeEquals(zoneOutboxLeaseValidatorSecret, progressServiceSecret) ||
                    FixedTimeEquals(zoneOutboxLeaseValidatorSecret, authTokenSecret) ||
                    FixedTimeEquals(zoneOutboxLeaseValidatorSecret, serverSecret) ||
                    FixedTimeEquals(zoneOutboxLeaseValidatorSecret, connectionKey))
                    throw new GatewaySecurityConfigurationException("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET は既存の Gateway / Auth / Progress secret と再利用できません。");
                zoneTransferHandoffSecret = FirstNonEmpty(read("ZONE_TRANSFER_HANDOFF_SECRET"));
                if (!Seamless.ZoneTransfer.ZoneTransferHandoffSecret.IsValidForRemoteV2(zoneTransferHandoffSecret,
                        new[] { authTokenSecret, serverSecret, connectionKey, progressServiceSecret, zoneOutboxLeaseValidatorSecret }))
                    throw new GatewaySecurityConfigurationException("remote progress には他 credential と異なる 32-byte ZONE_TRANSFER_HANDOFF_SECRET が必要です。");
                try
                {
                    ValidateRemoteRealtime(RedisRealtimeOptions.FromValues(
                        read(RedisRealtimeOptions.StoreVariable),
                        read(RedisRealtimeOptions.ConnectionVariable),
                        read(RedisRealtimeOptions.PrefixVariable)));
                }
                catch (InvalidOperationException exception)
                {
                    throw new GatewaySecurityConfigurationException("remote progress の realtime store 設定が不正です: " + exception.Message);
                }
            }

            if (!isDevelopment)
            {
                var problems = new List<string>();

                if (devTokenRequested)
                    problems.Add("GATEWAY_ALLOW_DEV_TOKEN は Development 環境でのみ有効にできます。");

                if (IsDevDefault(authTokenSecret, DevAuthTokenSecret))
                    problems.Add("AUTH_TOKEN_SECRET が未設定、または開発用の既定値のままです。");

                if (IsDevDefault(serverSecret, DevServerSecret))
                    problems.Add("GATEWAY_SERVER_SECRET が未設定、または開発用の既定値のままです。");

                if (IsDevDefault(connectionKey, DevConnectionKey))
                    problems.Add("GATEWAY_CONNECTION_KEY が未設定、または開発用の既定値のままです。");

                if (problems.Count > 0)
                {
                    throw new GatewaySecurityConfigurationException(
                        $"環境 '{environmentName}' では開発用の認証情報を使用できません: "
                        + string.Join(" / ", problems));
                }
            }

            return new GatewaySecurityOptions(
                environmentName,
                authTokenSecret,
                serverSecret,
                connectionKey,
                allowDevTokenFallback: isDevelopment && devTokenRequested,
                progressMode: progressMode,
                progressServiceAddress: progressServiceAddress,
                progressServiceSecret: progressServiceSecret,
                zoneOutboxLeaseValidatorSecret: zoneOutboxLeaseValidatorSecret,
                zoneTransferHandoffSecret: zoneTransferHandoffSecret);
        }

        /// <summary>
        /// Zone から提示されたサーバー間シークレットを固定時間比較で照合します。
        /// </summary>
        /// <param name="presented">相手が提示した値。</param>
        /// <returns>一致すれば <c>true</c>。</returns>
        public bool MatchesServerSecret(string? presented) => FixedTimeEquals(presented, ServerSecret);

        /// <summary>
        /// AuthServer 発行トークンを検証し、束縛されたユーザー ID を返します。
        /// クライアント申告の userId はトークン内の userId と一致する場合だけ許容します。
        /// </summary>
        /// <param name="authToken">クライアントが提示した authToken。</param>
        /// <param name="declaredUserId">クライアントが申告したユーザー ID。</param>
        /// <param name="nowUtc">現在時刻（UTC）。</param>
        /// <param name="authenticatedUserId">検証成功時にセッションへ束縛するユーザー ID。</param>
        /// <returns>受理する場合は <c>true</c>。</returns>
        public bool TryAuthenticate(
            string? authToken,
            string? declaredUserId,
            DateTimeOffset nowUtc,
            out string authenticatedUserId)
            => TryAuthenticate(authToken, declaredUserId, nowUtc, out authenticatedUserId, out _);

        /// <summary>Auth トークンを検証し、署名済み表示名もセッションへ渡します。</summary>
        public bool TryAuthenticate(
            string? authToken,
            string? declaredUserId,
            DateTimeOffset nowUtc,
            out string authenticatedUserId,
            out string displayName)
        {
            authenticatedUserId = string.Empty;
            displayName = string.Empty;

            if (string.IsNullOrEmpty(authToken))
                return false;

            if (AllowDevTokenFallback && FixedTimeEquals(authToken, DevFallbackToken))
            {
                if (string.IsNullOrWhiteSpace(declaredUserId))
                    return false;

                authenticatedUserId = declaredUserId;
                return true;
            }

            if (!Backend.Shared.AuthTokenCodec.TryValidate(
                    authToken, AuthTokenSecret, nowUtc, out string tokenUserId, out displayName, out _))
                return false;

            if (!string.IsNullOrWhiteSpace(declaredUserId) &&
                !string.Equals(declaredUserId, tokenUserId, StringComparison.Ordinal))
                return false;

            authenticatedUserId = tokenUserId;
            return true;
        }

        /// <summary>
        /// remote-progress 専用の認証境界です。通常の認証互換性を変えず、署名済み v3 の
        /// non-zero AuthSessionId だけを metadata として返します。raw token は返しません。
        /// </summary>
        public bool TryAuthenticateRemote(
            string? authToken,
            string? declaredUserId,
            DateTimeOffset nowUtc,
            out RemoteProgressAuthMetadata metadata)
        {
            metadata = default;
            if (string.IsNullOrEmpty(authToken) ||
                !Backend.Shared.AuthTokenCodec.TryValidate(authToken, AuthTokenSecret, nowUtc, out Backend.Shared.AuthTokenClaims claims) ||
                !claims.HasStableAuthSessionId ||
                (!string.IsNullOrWhiteSpace(declaredUserId) && !string.Equals(declaredUserId, claims.UserId, StringComparison.Ordinal)))
                return false;

            metadata = new RemoteProgressAuthMetadata(claims.UserId, claims.AuthSessionId.ToString("D"), claims.DisplayName);
            return true;
        }

        /// <summary>秘密情報を含まない、起動ログ用の一行要約を返します。</summary>
        public string DescribeForLog()
            => $"environment={EnvironmentName}, devTokenFallback={(AllowDevTokenFallback ? "enabled" : "disabled")}";

        private static bool IsDevDefault(string value, string devDefault)
            => string.Equals(value, devDefault, StringComparison.Ordinal);

        private static string? FirstNonEmpty(params string?[] values)
        {
            foreach (string? value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }

            return null;
        }

        private static bool ParseBoolean(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string normalized = value.Trim();
            return normalized.Equals("true", StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("1", StringComparison.Ordinal)
                || normalized.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        private static GatewayProgressMode ParseProgressMode(string? value)
        {
            if (string.Equals(value?.Trim(), "remote", StringComparison.OrdinalIgnoreCase))
                return GatewayProgressMode.Remote;
            throw new GatewaySecurityConfigurationException("GatewayServer requires GATEWAY_PROGRESS_MODE=remote.");
        }

        private static Uri ParseProgressAddress(string? value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? address) ||
                address.Scheme is not ("https" or "http") ||
                address.Scheme == "http" && !address.IsLoopback ||
                address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0 || address.AbsolutePath != "/")
                throw new GatewaySecurityConfigurationException("remote progress には HTTPS または loopback HTTP の origin PROGRESS_SERVICE_ADDRESS が必要です。");
            return address;
        }

        /// <summary>remote consumer の ownership key は Redis にだけ置く。memory fallback は入場を許可しない。</summary>
        internal static void ValidateRemoteRealtime(RedisRealtimeOptions realtime)
        {
            if (realtime is null) throw new ArgumentNullException(nameof(realtime));
            if (realtime.Kind != RealtimeStoreKind.Redis)
                throw new GatewaySecurityConfigurationException("GATEWAY_PROGRESS_MODE=remote には GATEWAY_REALTIME_STORE=redis が必要です。");
        }

        /// <summary>内容比較を固定時間で行う文字列比較（長さ不一致は即 false）。</summary>
        private static bool FixedTimeEquals(string? left, string? right)
        {
            if (left is null || right is null)
                return false;

            byte[] leftBytes = Encoding.UTF8.GetBytes(left);
            byte[] rightBytes = Encoding.UTF8.GetBytes(right);
            return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
        }
    }
}
