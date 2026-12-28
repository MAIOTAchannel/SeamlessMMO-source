/**
 * @file shape_ids.cpp
 * @brief 形状キー文字列から数値の ShapeId を得る関数(パック由来の連番ID・実行時生成のハッシュID)を実装する。
 */
#include "seamless/zone/shape_ids.hpp"
#include "seamless/zone/world_pack.hpp"
#include <stdexcept>

namespace seamless::zone {
/**
 * @brief ワールドパック内の全形状キーに、キー昇順で 1 から始まる連番の ShapeId を割り当てる。
 * @param pack ワールドパック。
 * @return キー→ShapeId の表(std::map の昇順なので割り当ては決定的)。
 * @throws std::invalid_argument 形状IDが空、またはノード間で重複している場合。
 */
ShapeIdTable pack_shape_ids(const world_pack &pack) {
  ShapeIdTable table;
  for (const auto &[node_id, node] : pack.nodes) {
    for (const auto &shape : node.shapes) {
      if (shape.id.empty() || !table.try_emplace(shape.id).second)
        throw std::invalid_argument("empty or duplicate pack shape ID: " +
                                    shape.id);
    }
  }
  std::uint64_t next = 1;
  for (auto &[key, id] : table)
    id.value = next++;
  return table;
}

/**
 * @brief 実行時に生成する形状の安定キーから、64bit FNV-1a ハッシュで ShapeId を作る。
 * @details 最上位ビット(bit63)を必ず立てる。パック由来ID(1 からの連番)と衝突しないための名前空間分離。
 * @param key 空でない安定キー。
 * @throws std::invalid_argument key が空の場合。
 */
ShapeId runtime_shape_id(std::string_view key) {
  if (key.empty())
    throw std::invalid_argument("empty runtime shape key");
  std::uint64_t hash = 14695981039346656037ULL;
  for (char byte : key)
    hash = (hash ^ static_cast<unsigned char>(byte)) * 1099511628211ULL;
  return {hash | (std::uint64_t{1} << 63)};
}
} // namespace seamless::zone
