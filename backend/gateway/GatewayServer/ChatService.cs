using System.Text;

namespace GatewayServer
{
    /// <summary>チャットの経路。数値はそのままクライアントへ配信する。</summary>
    internal enum ChatChannel
    {
        /// <summary>同じゾーンにいる全員へ。ゾーンをまたぐと届かない。</summary>
        Say = 0,
        /// <summary>所属パーティ全員へ。別ゾーンにいても届く。</summary>
        Party = 1,
        /// <summary>接続中の全員へ。</summary>
        Global = 2,
        /// <summary>所属ギルド全員へ。別 Gateway では受信時に所属を再検証する。</summary>
        Guild = 3,
    }

    /// <summary>送信要求の検査結果。</summary>
    internal enum ChatSendResult
    {
        /// <summary>配信してよい。</summary>
        Accepted = 0,
        /// <summary>中身が無いので破棄する。宛先にも本人にも何も返さない。</summary>
        Empty = 1,
        /// <summary>連投制限に掛かった。本人にだけシステムメッセージを返す。</summary>
        RateLimited = 2,
        /// <summary>パーティ未所属で Party へ送ろうとした。本人にだけシステムメッセージを返す。</summary>
        NoParty = 3,
        NoGuild = 4,
    }

    /// <summary>
    /// チャットの検証・整形・連投制限を担うサービス（ガント 58 番）。
    ///
    /// 宛先の決定に必要な情報（現在ゾーン・パーティ編成）はすべて Gateway が持っているため、
    /// ゾーンサーバーは一切関与しない。時刻は呼び出し側から渡し、連投制限をテストで
    /// 決定的に再現できるようにしている。
    ///
    /// 仕様は docs/chat-system-spec.md 第 4 章に対応する。
    /// </summary>
    internal sealed class ChatService
    {
        /// <summary>1 通あたりの最大文字数。超過分は切り捨てる。</summary>
        public const int MaxTextLength = 200;

        /// <summary>連投制限の判定窓。</summary>
        public static readonly TimeSpan RateLimitWindow = TimeSpan.FromSeconds(1);

        /// <summary>判定窓あたりに許可する通数。</summary>
        public const int MaxMessagesPerWindow = 3;

        private readonly IChatRateLimitStore _rateLimitStore;

        public ChatService(IChatRateLimitStore? rateLimitStore = null)
        {
            // 既存の単一 Gateway 構成は設定追加なしで同じ判定にする。
            _rateLimitStore = rateLimitStore ?? new InMemoryChatRateLimitStore();
        }

        /// <summary>
        /// 送信要求を検査し、配信してよい場合は整形済みの本文を返します。
        /// </summary>
        /// <param name="userId">送信者。</param>
        /// <param name="channel">送信先チャンネル。</param>
        /// <param name="rawText">クライアントから届いた本文。</param>
        /// <param name="hasParty">送信者がパーティに所属しているか。</param>
        /// <param name="nowUtc">現在時刻。</param>
        /// <param name="sanitizedText">配信に使う整形済み本文。</param>
        /// <returns>検査結果。</returns>
        public ChatSendResult TrySend(
            string userId,
            ChatChannel channel,
            string rawText,
            bool hasParty,
            DateTime nowUtc,
            out string sanitizedText)
            => TrySend(userId, channel, rawText, hasParty, hasGuild: false, nowUtc, out sanitizedText);

        public ChatSendResult TrySend(
            string userId,
            ChatChannel channel,
            string rawText,
            bool hasParty,
            bool hasGuild,
            DateTime nowUtc,
            out string sanitizedText)
        {
            sanitizedText = Sanitize(rawText);

            if (sanitizedText.Length == 0)
                return ChatSendResult.Empty;

            if (channel == ChatChannel.Party && !hasParty)
                return ChatSendResult.NoParty;
            if (channel == ChatChannel.Guild && !hasGuild)
                return ChatSendResult.NoGuild;

            // 中身のある発言だけを連投としてカウントする（空送信で枠を消費させない）。
            if (!_rateLimitStore.TryConsume(
                    userId,
                    nowUtc,
                    RateLimitWindow,
                    MaxMessagesPerWindow))
                return ChatSendResult.RateLimited;

            return ChatSendResult.Accepted;
        }

        /// <summary>
        /// 本文を配信できる形へ整えます。制御文字を除去し、改行はスペースへ置換し、
        /// 前後の空白を落としたうえで最大文字数へ切り詰めます。
        /// </summary>
        /// <param name="rawText">クライアントから届いた本文。</param>
        /// <returns>整形済みの本文。中身が無い場合は空文字。</returns>
        public static string Sanitize(string? rawText)
        {
            if (string.IsNullOrEmpty(rawText))
                return string.Empty;

            var builder = new StringBuilder(Math.Min(rawText.Length, MaxTextLength));
            foreach (char c in rawText)
            {
                // 改行・タブは表示崩れの原因になるだけなのでスペースへ寄せる。
                if (c == '\n' || c == '\r' || c == '\t')
                {
                    builder.Append(' ');
                    continue;
                }

                if (char.IsControl(c))
                    continue;

                builder.Append(c);
            }

            string text = builder.ToString().Trim();
            return text.Length > MaxTextLength ? text[..MaxTextLength] : text;
        }

        /// <summary>
        /// 切断したユーザーのプロセスローカルな連投記録を回収します。
        /// 共有ストアは別 Gateway の有効な枠を消さず TTL で回収するため、cleanup 非対応なら何もしません。
        /// </summary>
        /// <param name="userId">切断したユーザー。</param>
        public void Forget(string userId)
        {
            if (_rateLimitStore is IChatRateLimitCleanup cleanup)
                cleanup.Forget(userId);
        }

        /// <summary>
        /// 検査結果に対応する、本人へ返すシステムメッセージを返します。
        /// </summary>
        /// <param name="result">検査結果。</param>
        /// <returns>返すべき文言。返す必要が無い場合は空文字。</returns>
        public static string DescribeFailure(ChatSendResult result) => result switch
        {
            ChatSendResult.RateLimited => "発言が速すぎます。少し待ってから送信してください。",
            ChatSendResult.NoParty => "パーティに所属していないため、パーティチャットは使えません。",
            ChatSendResult.NoGuild => "ギルドに所属していないため、ギルドチャットは使えません。",
            _ => string.Empty,
        };
    }
}
