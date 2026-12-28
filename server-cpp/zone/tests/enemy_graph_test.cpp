#include <seamless/zone/enemy_field.hpp>
#include <stdexcept>
using namespace seamless::zone;
int main() {
  world_pack pack;
  boost::json::object fields;
  fields["behaviorGraph"] = nullptr;
  pack.assets["enemy"] = boost::json::object{{"fields", fields}};
  auto &graph = pack.assets.at("enemy").at("fields").at("behaviorGraph");
  for (const auto kind :
       {EnemyGraph::none, EnemyGraph::slime, EnemyGraph::archer,
        EnemyGraph::guardian, EnemyGraph::fallback}) {
    if (kind != EnemyGraph::none) {
      constexpr std::array guids{"606b8e3bf336a5b4e967afcc6f128eda",
                                 "8ee1caf07d9b6524e98e1afea6b5143e",
                                 "3d21a12abb6fe8e4fa40e2117d500b14",
                                 "1e1ee644c5cd5514581f57828612a545"};
      graph = boost::json::object{
          {"reference", std::string(guids.at(static_cast<unsigned>(kind) - 1)) +
                            "/1/asset"}};
    }
    const auto loaded = load_enemy_graph(pack, "enemy");
    if (loaded != kind)
      return 1;
    EnemyGraphRunner runner(loaded);
    int evaluations{}, updates{}, ends{};
    std::vector<EnemyBranch> starts;
    bool attacking = false;
    auto tick = [&](int frame) {
      runner.tick(
          frame,
          [&](EnemyBranch b) {
            ++evaluations;
            return b == EnemyBranch::wander ||
                   (attacking &&
                    (b == EnemyBranch::melee || b == EnemyBranch::ranged));
          },
          [&](EnemyBranch) {
            ++updates;
            return BranchStatus::running;
          },
          [&](EnemyBranch b) { starts.push_back(b); },
          [&](EnemyBranch) { ++ends; });
    };
    tick(1);
    attacking = true;
    tick(2);
    if (kind == EnemyGraph::none) {
      if (evaluations || updates || !starts.empty() || ends || runner.active())
        return 2;
    } else {
      const auto attack =
          kind == EnemyGraph::fallback || kind == EnemyGraph::archer
              ? EnemyBranch::ranged
              : EnemyBranch::melee;
      if (starts != std::vector{EnemyBranch::wander, attack} || ends != 1 ||
          updates != 4)
        return 3;
    }
  }
}
