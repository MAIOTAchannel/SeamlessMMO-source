#include "seamless/zone/prefab_catalog.hpp"
#include "seamless/zone/enemy_field.hpp"
#include <gtest/gtest.h>
#include <boost/json.hpp>
#include <openssl/sha.h>
#include <fstream>
#include <cstdlib>
#include <unistd.h>

namespace {
namespace fs=std::filesystem;
using namespace boost::json;
using namespace seamless::zone;
class WorldPack : public ::testing::Test {
protected:
    fs::path dir=fs::temp_directory_path()/("zone-pack-test-"+std::to_string(getpid()));
    object manifest,world;
    std::string geometry="SZWD";
    static void put(std::string& bytes,size_t at,uint64_t n,unsigned width) {
        for(unsigned i=0;i<width;i++) bytes.at(at+i)=static_cast<char>(n>>(8*i));
    }
    void SetUp() override {
        fs::create_directory(dir);
        manifest=parse(R"({"schemaMajor":1,"schemaMinor":0,"toolVersion":1,"editor":"test","coordinates":"Unity LH Y-up metres","dependencies":[],"scenes":[{"guid":"s","logicalZone":"test","defaultId":1,"origin":[1,2,3]}],"blobs":[]})").as_object();
        world=parse(R"({"nodes":[{"id":"a","parent":null,"scope":"s","active":true,"activeInHierarchy":true,"layer":0,"position":[5,6,7],"scale":[1,1,1],"rotation":[0,0,0,1],"matrix":[1,0,0,5,0,1,0,6,0,0,1,7,0,0,0,1],"shapes":[]}],"assets":{},"prefabs":{}})").as_object();
        geometry.resize(12);
        put(geometry,4,1,2);
    }
    void enemy_fixture() {
        world.at("nodes").at(0).as_object()["scope"]="Entity/Test";
        world["prefabs"]=object{{"Entity/Test","a"}};
        world["assets"]=parse(R"({"enemy":{"kind":"EnemyDefinition","fields":{"respawnDelaySec":1,"prefabKey":"Entity/Test","projectileKey":null,"behaviorGraph":null}},"layout":{"kind":"EnemyFieldLayout","fields":{"placements.Array.size":2,"placements.Array.data[0].zoneIntId":21,"placements.Array.data[1].zoneIntId":23,"placements.Array.data[1].label":"guardian","placements.Array.data[1].position":[0,0,0],"placements.Array.data[1].maxAlive":1,"placements.Array.data[1].spawnRadius":0,"placements.Array.data[0].definition":null,"placements.Array.data[1].definition":{"reference":"enemy"}}}})");
    }
    void TearDown() override {fs::remove_all(dir);}
    void chunk(unsigned kind,unsigned count,unsigned stride) {
        geometry.resize(40+count*stride);
        put(geometry,8,1,4); put(geometry,12,kind,4); put(geometry,16,40,8);
        put(geometry,24,count*stride,8);put(geometry,32,count,4);put(geometry,36,stride,4);
    }
    void write(bool badHash=false) {
        array blobs;
        auto blob=[&](const char* name,const char* type,const std::string& b,size_t count){
            unsigned char hash[32];SHA256(reinterpret_cast<const unsigned char*>(b.data()),b.size(),hash);
            std::string hex;for(auto x:hash){hex+="0123456789abcdef"[x>>4];hex+="0123456789abcdef"[x&15];}
            blobs.emplace_back(object{{"name",name},{"type",type},{"size",b.size()},{"count",count},{"sha256",badHash?"bad":hex}});
            std::ofstream(dir/name,std::ios::binary)<<b;
        };
        blob("world.json","world",serialize(world),world.at("nodes").as_array().size());
        blob("geometry.bin","geometry",geometry,static_cast<unsigned char>(geometry.at(8)));
        manifest["blobs"]=blobs;
        std::ofstream(dir/"manifest.json")<<serialize(manifest);
    }
};
TEST_F(WorldPack,NullableEnemyFields) {
    enemy_fixture();
    write();
    const auto pack=load_pack(dir);
    EXPECT_TRUE(load_enemy_placements(pack,"layout",21,{}).empty());
    auto active=load_enemy_placements(pack,"layout",23,{});
    ASSERT_EQ(active.size(),1u);
    EXPECT_EQ(active.front().definition_id,"enemy");
    EXPECT_TRUE(pack.assets.at("enemy").at("fields").at("behaviorGraph").is_null());
    EXPECT_TRUE(pack.assets.at("layout").at("fields").at("placements.Array.data[0].definition").is_null());
    EXPECT_EQ(pack.assets.at("layout").at("fields").at("placements.Array.data[1].definition").at("reference"),"enemy");
}
TEST_F(WorldPack,EnemyGraphRequiresExternalTargetWhenAssigned) {
    enemy_fixture();
    auto& fields=world.at("assets").at("enemy").at("fields").as_object();
    fields["behaviorGraph"]=object{{"reference","graph"}};
    write(); EXPECT_THROW(load_pack(dir),std::runtime_error);
    world["external"]=array{"graph"};
    write(); EXPECT_NO_THROW(load_pack(dir));
    fields["behaviorGraph"]=object{{"reference","a"}};
    write(); EXPECT_THROW(load_pack(dir),std::runtime_error);
    fields["behaviorGraph"]=object{};
    write(); EXPECT_THROW(load_pack(dir),std::runtime_error);
}
TEST_F(WorldPack,PlacementRequiresEnemyDefinitionWhenAssigned) {
    enemy_fixture();
    auto& fields=world.at("assets").at("layout").at("fields").as_object();
    for(auto id:{"missing","layout","a"}) {
        fields["placements.Array.data[0].definition"]=object{{"reference",id}};
        write(); EXPECT_THROW(load_pack(dir),std::runtime_error);
    }
}
TEST_F(WorldPack,EnemyPrefabAndProjectileKeys) {
    enemy_fixture();
    auto& f=world.at("assets").at("enemy").at("fields").as_object();
    for(const char* key:{""," \t\u3000","Entity/Test"}) {
        f["projectileKey"]=key;
        write(); EXPECT_NO_THROW(load_pack(dir));
    }
    f["projectileKey"]="Entity/Missing";
    write(); EXPECT_THROW(load_pack(dir),std::runtime_error);
    f["projectileKey"]=nullptr;
    for(const char* key:{"","Entity/Missing"}) {
        f["prefabKey"]=key;write(); EXPECT_THROW(load_pack(dir),std::runtime_error);
    }
    f["prefabKey"]=nullptr;write(); EXPECT_THROW(load_pack(dir),std::runtime_error);
}
TEST_F(WorldPack,DirectorAndGuardianOptionalReferences) {
    enemy_fixture();
    auto& node=world.at("nodes").at(0).as_object();
    node["scripts"]=parse(R"([{"type":"EnemyFieldDirector","fields":{"layout":null}},{"type":"TrailGuardianEnemy","fields":{"definition":null}}])");
    manifest["defaultEnemyLayout"]=nullptr;
    write();EXPECT_NO_THROW(load_pack(dir));
    manifest["defaultEnemyLayout"]="layout";
    auto& guardian=node.at("scripts").at(1).at("fields").as_object();
    guardian["definition"]=object{{"reference","enemy"}};
    write();EXPECT_NO_THROW(load_pack(dir));
    guardian["definition"]=object{{"reference","layout"}};
    write();EXPECT_THROW(load_pack(dir),std::runtime_error);
    guardian["definition"]=nullptr;
    manifest["defaultEnemyLayout"]="enemy";
    write();EXPECT_THROW(load_pack(dir),std::runtime_error);
}
TEST_F(WorldPack,Origin){write();EXPECT_EQ(load_pack(dir).nodes.at("a").matrix[3],4);}
TEST_F(WorldPack,Empty){world["nodes"]=array{};write();EXPECT_TRUE(load_pack(dir).nodes.empty());}
TEST_F(WorldPack,Major){manifest["schemaMajor"]=2;write();EXPECT_THROW(load_pack(dir),std::runtime_error);}
TEST_F(WorldPack,Hash){write(true);EXPECT_THROW(load_pack(dir),std::runtime_error);}
TEST_F(WorldPack,Cycle){world.at("nodes").at(0).as_object()["parent"]="a";write();EXPECT_THROW(load_pack(dir),std::runtime_error);}
TEST_F(WorldPack,Missing){world.at("nodes").at(0).as_object()["parent"]="z";write();EXPECT_THROW(load_pack(dir),std::runtime_error);}
TEST_F(WorldPack,OffsetOverflow){chunk(1,1,12);put(geometry,16,UINT64_MAX,8);write();EXPECT_THROW(load_pack(dir),std::runtime_error);}
TEST_F(WorldPack,Product){chunk(1,1,12);put(geometry,32,UINT32_MAX,4);write();EXPECT_THROW(load_pack(dir),std::runtime_error);}
TEST_F(WorldPack,Overlap){chunk(1,1,12);put(geometry,16,39,8);write();EXPECT_THROW(load_pack(dir),std::runtime_error);}
TEST_F(WorldPack,NaN){chunk(1,1,12);put(geometry,40,0x7fc00000,4);write();EXPECT_THROW(load_pack(dir),std::runtime_error);}
TEST_F(WorldPack,Infinity){chunk(4,1,4);put(geometry,40,0x7f800000,4);write();EXPECT_THROW(load_pack(dir),std::runtime_error);}
TEST_F(WorldPack,Truncated){chunk(2,1,12);geometry.pop_back();write();EXPECT_THROW(load_pack(dir),std::runtime_error);}
TEST_F(WorldPack,IndexOutsideVertexArray) {
    // Three tightly packed directory entries followed by V=1, T=1 and one submesh.
    geometry.resize(128);put(geometry,8,3,4);
    size_t offset=96;
    for(unsigned i=0;i<3;i++) {
        size_t entry=12+28*i;unsigned stride=i==2?8:12;
        put(geometry,entry,i+1,4);put(geometry,entry+4,offset,8);
        put(geometry,entry+12,stride,8);put(geometry,entry+20,1,4);put(geometry,entry+24,stride,4);offset+=stride;
    }
    put(geometry,124,1,4);
    world["assets"]=parse(R"({"m":{"kind":"mesh","vertex":0,"triangle":1,"submesh":2}})");
    write();ASSERT_NO_THROW(load_pack(dir));
    put(geometry,108,1,4);write();EXPECT_THROW(load_pack(dir),std::runtime_error);
    put(geometry,108,0,4);put(geometry,124,2,4);write();EXPECT_THROW(load_pack(dir),std::runtime_error);
}
TEST_F(WorldPack,HoleByteCount) {
    geometry.resize(86);put(geometry,8,2,4);
    put(geometry,12,4,4);put(geometry,16,68,8);put(geometry,24,16,8);put(geometry,32,4,4);put(geometry,36,4,4);
    put(geometry,40,5,4);put(geometry,44,84,8);put(geometry,52,2,8);put(geometry,60,2,4);put(geometry,64,1,4);
    world["assets"]=parse(R"({"t":{"kind":"terrain","n":2,"h":1,"height":0,"holes":1}})");
    write();EXPECT_THROW(load_pack(dir),std::runtime_error);
}
TEST_F(WorldPack,MissingSerializedReference) {
    world.at("nodes").at(0).as_object()["scripts"]=parse(R"([{"type":"Example","fields":{"target":{"reference":"missing"}}}])");
    write();EXPECT_THROW(load_pack(dir),std::runtime_error);
}
}
