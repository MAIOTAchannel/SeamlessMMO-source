using System.Collections.Generic;
using UnityEngine;

// サーバー・クライアントの双方でエンティティを管理するクラス
public class NetworkEntityManager
{
    // IDとオブジェクトの紐付け辞書
    private static Dictionary<int, GameObject> entities = new Dictionary<int, GameObject>();

    // 合成 ID（docs/seamless-gateway-design.md 第7章）:
    // 上位 8bit をゾーン識別子、下位 24bit をローカル採番とし、複数ゾーンを跨いでも ID が衝突しない。
    private const int ZoneIdShift = 24;
    private const int LocalIdMask = 0x00FFFFFF;

    // despawn したローカル採番を再利用する空き番号プール（24bit を「同時存在数」だけの制約にする）
    private static readonly Queue<int> freeLocalIds = new Queue<int>();
    private static int nextLocalId = 0;

    // サーバーのゾーン ID。未設定（クライアント）のときは -1。
    private static int serverZoneId = -1;

    // ==========================================
    // サーバー専用の処理
    // ==========================================

    /// <summary>
    /// 発行する合成 ID の上位 8bit に埋め込むゾーン ID を設定します。
    /// サーバー起動時（GatewayConnector.Awake）に一度だけ呼びます。
    /// </summary>
    /// <param name="zoneId">このサーバーのゾーン ID（0〜255）。</param>
    public static void ConfigureServerZoneId(int zoneId)
    {
        serverZoneId = Mathf.Clamp(zoneId, 0, 255);
    }

    /// <summary>
    /// サーバー側でエンティティをスポーンさせるためのメソッド。
    /// ゾーン ID 付きの合成 ID を発行するため、別ゾーンが発行した ID と衝突しません。
    /// </summary>
    /// <param name="obj"></param>
    /// <returns></returns>
    public static int SpawnEntityOnServer(GameObject obj)
    {
        int local = freeLocalIds.Count > 0 ? freeLocalIds.Dequeue() : nextLocalId++;
        int zonePrefix = serverZoneId > 0 ? serverZoneId : 0;
        int newId = (zonePrefix << ZoneIdShift) | (local & LocalIdMask);
        entities.Add(newId, obj);
        return newId;
    }

    // ==========================================
    // クライアント・サーバー共通の処理
    // ==========================================

    // IDを指定してリストに登録する（主にクライアントが受信時に使う）
    /// <summary>
    /// 受信側で既知の ID を GameObject に結び付けます。既存 ID は上書きせず、先着した登録を維持します。
    /// </summary>
    /// <param name="id">対象を識別する ID。</param>
    /// <param name="obj">処理対象のゲームオブジェクト。</param>
    public static void RegisterEntity(int id, GameObject obj)
    {
        if (!entities.ContainsKey(id))
        {
            entities.Add(id, obj);
        }
    }

    /// <summary>
    /// GameObject を生成し直さずに登録キーだけを変更します。元 ID がない場合や新 ID が使用中の場合は変更しません。
    /// </summary>
    /// <param name="oldId">変更前の ID。</param>
    /// <param name="newId">変更後の ID。</param>
    /// <returns>処理に成功した場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    public static bool TryReassignEntityId(int oldId, int newId)
    {
        if (oldId == newId)
        {
            return entities.ContainsKey(oldId);
        }

        if (!entities.TryGetValue(oldId, out GameObject obj) || entities.ContainsKey(newId))
        {
            return false;
        }

        entities.Remove(oldId);
        entities.Add(newId, obj);
        return true;
    }

    // IDからオブジェクトを取得する
    /// <summary>
    /// 登録表に存在しない ID を例外にせず <c>null</c> として扱えるよう参照を検索します。
    /// </summary>
    /// <param name="id">対象を識別する ID。</param>
    /// <returns>取得したエンティティ。</returns>
    public static GameObject GetEntity(int id)
    {
        if (entities.TryGetValue(id, out GameObject obj))
        {
            return obj;
        }
        return null; // 見つからない場合
    }

    /// <summary>
    /// GameObject からエンティティ ID を逆引きする。登録されていなければ -1 を返す。
    /// </summary>
    public static int GetEntityId(GameObject obj)
    {
        foreach (var kv in entities)
        {
            if (kv.Value == obj) return kv.Key;
        }
        return -1;
    }

    // 破壊時の処理
    /// <summary>
    /// 登録表から参照を外し、Addressables 管理下かどうかをスポーナーに判断させて正しい方法でインスタンスを解放します。
    /// </summary>
    /// <param name="id">対象を識別する ID。</param>
    /// <param name="recycle">
    /// true なら真の破壊としてローカル採番を空き番号プールへ戻す。
    /// ハンドオフ元の破棄（移行先で同一実体が生存し続ける場合）は false を渡し、ID を回収しない。
    /// </param>
    public static void RemoveEntity(int id, bool recycle = true)
    {
        if (entities.TryGetValue(id, out GameObject obj))
        {
            entities.Remove(id);

            // 回収は「自ゾーン産まれ かつ 真の破壊」のみ。他ゾーン産 ID を回収すると発行元と衝突する。
            if (recycle && serverZoneId >= 0 && (id >> ZoneIdShift) == (serverZoneId > 0 ? serverZoneId : 0))
                freeLocalIds.Enqueue(id & LocalIdMask);

            // Addressables ハンドルのリークを防ぐため、生成元の Spawner に破棄を委譲する
            NetworkEntitySpawner.Release(obj);
        }
    }
}
