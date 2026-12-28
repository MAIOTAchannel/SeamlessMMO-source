#include "seamless/zone/world_pack.hpp"
#include <openssl/sha.h>
#include <algorithm>
#include <bit>
#include <cmath>
#include <fstream>
#include <limits>
#include <set>

namespace seamless::zone {
namespace {
using namespace boost::json;
using bytes = std::vector<std::uint8_t>;
void check(bool ok, const char* reason) { if (!ok) throw std::runtime_error(reason); }
bytes read_file(const std::filesystem::path& p) {
    std::ifstream in(p,std::ios::binary | std::ios::ate);
    auto n=in.tellg();
    check(n>=0 && n<=512LL*1024*1024,"missing or oversized pack file");
    bytes data(static_cast<size_t>(n));
    in.seekg(0);
    check(static_cast<bool>(in.read(reinterpret_cast<char*>(data.data()),n)),"truncated file");
    return data;
}
void finite_json(const value& v) {
    if(v.is_double()) check(std::isfinite(v.as_double()),"nonfinite JSON number");
    else if(v.is_object()) for(auto& item:v.as_object()) finite_json(item.value());
    else if(v.is_array()) for(auto& item:v.as_array()) finite_json(item);
}
value decode(const bytes& b) {
    auto v=parse({reinterpret_cast<const char*>(b.data()),b.size()});
    finite_json(v);
    return v;
}
std::string str(const value& v) { return std::string(v.as_string()); }
std::uint64_t num(const value& v) { return v.to_number<std::uint64_t>(); }
std::string digest(const bytes& b) {
    unsigned char hash[SHA256_DIGEST_LENGTH];
    SHA256(b.data(),b.size(),hash);
    std::string result;
    for(auto x:hash) {result+="0123456789abcdef"[x>>4];result+="0123456789abcdef"[x&15];}
    return result;
}
std::uint64_t le(const bytes& b,size_t at,unsigned width) {
    check(at<=b.size() && width<=b.size()-at,"short integer");
    std::uint64_t v=0;
    for(unsigned i=0;i<width;i++) v|=std::uint64_t(b[at+i])<<(8*i);
    return v;
}
void chunks(world_pack& p,const bytes& b,std::uint64_t count) {
    check(le(b,0,4)==0x44575a53 && le(b,4,2)==1,"geometry header");
    check(le(b,8,4)==count && count<=(b.size()-12)/28,"chunk table");
    size_t end=12+size_t(count)*28;
    constexpr unsigned strides[]={0,12,12,8,4,1,4};
    for(size_t i=0;i<count;i++) {
        size_t a=12+i*28;
        auto kind=le(b,a,4),off=le(b,a+4,8),len=le(b,a+12,8),n=le(b,a+20,4),s=le(b,a+24,4);
        check(kind>=1 && kind<=6 && s==strides[kind] && n*s==len,"chunk format");
        check(off==end && len<=b.size()-end,"chunk overlap or size");
        auto start=b.begin()+static_cast<std::ptrdiff_t>(end);
        end+=static_cast<size_t>(len);
        bytes payload(start,b.begin()+static_cast<std::ptrdiff_t>(end));
        if(kind==1 || kind==4 || kind==6) for(size_t k=0;k<len;k+=4)
            check(std::isfinite(std::bit_cast<float>(static_cast<uint32_t>(le(payload,k,4)))),"nonfinite geometry");
        p.geometry.push_back({uint32_t(kind),uint32_t(n),uint32_t(s),std::move(payload)});
    }
    check(end==b.size(),"trailing geometry");
}
float finite_float(const value& v) {
    auto f=v.to_number<float>();
    check(std::isfinite(f),"nonfinite or overflowing float");
    return f;
}
void vector_field(const value& v,size_t size) {
    auto& a=v.as_array();check(a.size()==size,"wrong vector length");
    for(auto& x:a) finite_float(x);
}
void translate(value& v,const std::array<double,3>& origin) {
    vector_field(v,3);
    for(size_t i=0;i<3;i++) {
        float f=finite_float(v.at(i))-static_cast<float>(origin[i]);
        check(std::isfinite(f),"translated position overflow");
        v.at(i)=f;
    }
}
void local_fields(world_node& n,const std::array<double,3>& origin) {
    auto& p=n.properties;
    if(n.parent.empty() && p.contains("position")) translate(p.at("position"),origin);
    p["matrix"]=value_from(n.matrix);
    if(auto scripts=p.if_contains("scripts")) for(auto& script:scripts->as_array()) {
        auto& fields=script.at("fields").as_object();
        if(script.at("type")=="GatewayConnector") translate(fields.at("playerRespawnPosition"),origin);
        if(script.at("type")=="ServerMovementSystem") {
            if(fields.at("_hasBakedSpawnPosition").as_bool()) translate(fields.at("_bakedSpawnPosition"),origin);
            auto y=finite_float(fields.at("_fallThresholdY"))-static_cast<float>(origin[1]);
            check(std::isfinite(y),"threshold overflow");fields["_fallThresholdY"]=y;
        }
    }
}
// Unicode White_Space, matching String.IsNullOrWhiteSpace on a valid UTF-8 JSON string.
bool blank_key(const value& v) {
    if(v.is_null()) return true;
    std::string_view key=v.as_string();
    constexpr std::string_view blanks[]={" ","\t","\n","\v","\f","\r","\u0085","\u00a0","\u1680",
        "\u2000","\u2001","\u2002","\u2003","\u2004","\u2005","\u2006","\u2007","\u2008","\u2009",
        "\u200a","\u2028","\u2029","\u202f","\u205f","\u3000"};
    while(!key.empty()) {
        auto match=std::find_if(std::begin(blanks),std::end(blanks),[&](auto blank){return key.starts_with(blank);});
        if(match==std::end(blanks)) return false;
        key.remove_prefix(match->size());
    }
    return true;
}
void validate_assets(const world_pack& p) {
    for(auto& entry:p.assets) {
        auto& a=entry.value().as_object();
        auto chunk=[&](const char* field,unsigned kind)->const world_chunk& {
            auto i=num(a.at(field));
            check(i<p.geometry.size() && p.geometry[i].kind==kind,"asset chunk reference");
            return p.geometry[i];
        };
        if(a.at("kind")=="mesh") {
            auto& v=chunk("vertex",1); auto& t=chunk("triangle",2); auto& s=chunk("submesh",3);
            for(size_t i=0;i<t.bytes.size();i+=4) check(le(t.bytes,i,4)<v.count,"triangle index");
            uint64_t end=0;
            for(size_t i=0;i<s.bytes.size();i+=8) {
                auto start=le(s.bytes,i,4),len=le(s.bytes,i+4,4);
                check(start==end && start+len<=t.count,"submesh interval");
                end+=len;
            }
            check(end==t.count,"submesh coverage");
        } else if(a.at("kind")=="terrain") {
            auto n=num(a.at("n")),h=num(a.at("h"));
            check(n>=2 && n<=65535 && h==n-1,"terrain dimensions");
            if(a.contains("centerHeight")) check(chunk("centerHeight",6).count==h*h,"terrain center references");
            check(chunk("height",4).count==n*n && chunk("holes",5).count==(h*h+7)/8,"terrain grid size");
        }
    }
}
}
world_pack load_pack(const std::filesystem::path& dir) {
    try {
        world_pack p;
        p.manifest=decode(read_file(dir/"manifest.json")).as_object();
        check(num(p.manifest.at("schemaMajor"))==1,"unknown world pack major");
        num(p.manifest.at("schemaMinor"));
        num(p.manifest.at("toolVersion"));
        p.manifest.at("editor").as_string();
        check(p.manifest.at("coordinates")=="Unity LH Y-up metres","coordinate convention");
        for(auto& dep:p.manifest.at("dependencies").as_array()) {
            dep.at("path").as_string(); dep.at("guid").as_string(); dep.at("hash").as_string();
        }
        std::set<std::string> seen;
        object world;
        for(auto& blob:p.manifest.at("blobs").as_array()) {
            auto& b=blob.as_object();auto name=str(b.at("name"));
            bool geo=name=="geometry.bin";
            check((geo || name=="world.json") && seen.insert(name).second,"unexpected blob");
            check(b.at("type")==(geo?"geometry":"world"),"blob type");
            auto data=read_file(dir/name);
            check(data.size()==num(b.at("size")) && digest(data)==str(b.at("sha256")),"blob integrity");
            if(geo) chunks(p,data,num(b.at("count")));
            else {
                world=decode(data).as_object();
                check(world.at("nodes").as_array().size()==num(b.at("count")),"node count");
            }
        }
        check(seen.size()==2,"missing blob");
        p.assets=world.at("assets").as_object();
        validate_assets(p);
        std::map<std::string,std::array<double,3>> origins;
        for(auto& scene:p.manifest.at("scenes").as_array()) {
            auto& s=scene.as_object();auto& o=s.at("origin").as_array();
            check(o.size()==3,"origin dimension");
            s.at("logicalZone").as_string();num(s.at("defaultId"));
            std::array<double,3> v{};
            for(size_t i=0;i<3;i++){v[i]=o[i].to_number<double>();check(std::isfinite(static_cast<float>(v[i])),"origin outside float range");}
            if(auto nav=s.if_contains("bakedNavMesh"); nav && nav->as_bool())
                check(v==std::array<double,3>{},"nonzero origin with baked navmesh");
            check(origins.emplace(str(s.at("guid")),v).second,"duplicate scene");
        }
        for(auto& item:world.at("nodes").as_array()) {
            auto& o=item.as_object();world_node n{};
            n.id=str(o.at("id"));n.scope=str(o.at("scope"));n.properties=o;
            auto layer=num(o.at("layer"));check(layer<=31,"invalid layer");n.layer=static_cast<unsigned>(layer);
            n.active=o.at("active").as_bool();n.active_in_hierarchy=o.at("activeInHierarchy").as_bool();
            vector_field(o.at("position"),3);vector_field(o.at("scale"),3);vector_field(o.at("rotation"),4);
            if(!o.at("parent").is_null()) n.parent=str(o.at("parent"));
            auto& m=o.at("matrix").as_array();check(m.size()==16,"matrix size");
            for(size_t i=0;i<16;i++) {
                n.matrix[i]=m[i].to_number<float>();
                if(i%4==3 && i<12 && origins.contains(n.scope)) n.matrix[i]-=static_cast<float>(origins.at(n.scope)[i/4]);
                check(std::isfinite(n.matrix[i]),"nonfinite matrix");
            }
            if(origins.contains(n.scope)) local_fields(n,origins.at(n.scope));
            for(auto& shape:o.at("shapes").as_array()) {
                auto& s=shape.as_object();
                world_shape typed{str(s.at("id")),str(s.at("type")),s.at("material").is_null()?"":str(s.at("material")),
                    s.at("enabled").as_bool(),s.at("trigger").as_bool(),finite_float(s.at("contactOffset")),s.at("data").as_object()};
                check(typed.contact_offset>=0,"negative contact offset");
                auto& dimensions=typed.dimensions;
                if(typed.type=="MeshCollider") dimensions.at("mesh").as_string();
                else if(typed.type=="TerrainCollider") dimensions.at("terrain").as_string();
                else {
                    vector_field(dimensions.at("center"),3);
                    if(typed.type=="BoxCollider") vector_field(dimensions.at("size"),3);
                    else {
                        check(typed.type=="SphereCollider" || typed.type=="CapsuleCollider","unknown shape");
                        check(finite_float(dimensions.at("radius"))>=0,"radius");
                        if(typed.type=="CapsuleCollider") {
                            check(finite_float(dimensions.at("height"))>=0 && num(dimensions.at("direction"))<=2,"capsule dimensions");
                        }
                    }
                }
                n.shapes.push_back(std::move(typed));
                auto& data=shape.at("data").as_object();
                for(auto key:{"mesh","terrain"}) if(auto ref=data.if_contains(key))
                    check(p.assets.at(str(*ref)).at("kind")==key,"shape asset reference");
            }
            check(!n.id.empty() && p.nodes.emplace(n.id,n).second,"duplicate node");
        }
        std::set<std::string> complete;
        for(auto& [id,node]:p.nodes) {
            std::set<std::string> path;
            for(auto cur=&node;!complete.contains(cur->id);) {
                check(path.insert(cur->id).second,"node cycle");
                if(cur->parent.empty()) break;
                cur=&p.nodes.at(cur->parent);
                check(cur->scope==node.scope,"cross-scope parent");
            }
            complete.insert(path.begin(),path.end());
        }
        for(auto& pair:world.at("prefabs").as_object()) {
            auto id=str(pair.value());
            check(p.nodes.contains(id) && p.nodes.at(id).parent.empty() && p.nodes.at(id).scope==pair.key(),"prefab root reference");
            p.prefabs.emplace(std::string(pair.key()),id);
        }
        std::set<std::string> references;
        for(auto& [id,n]:p.nodes) {
            check(origins.contains(n.scope) || p.prefabs.contains(n.scope),"missing node scope");
            check(references.insert(id).second,"duplicate object ID");
            if(auto components=n.properties.if_contains("components"))
                for(auto& component:components->as_array()) check(references.insert(str(component)).second,"duplicate component ID");
        }
        for(auto& a:p.assets) references.insert(std::string(a.key()));
        std::set<std::string> external;
        if(auto ext=world.if_contains("external")) for(auto& ref:ext->as_array()) external.insert(str(ref));
        references.insert(external.begin(),external.end());
        auto validate_fields=[&](const object& fields){
            for(auto& field:fields) if(field.value().is_object())
                if(auto ref=field.value().as_object().if_contains("reference"))
                    check(references.contains(str(*ref)),"missing serialized reference");
        };
        auto optional_asset=[&](const value& v,const char* kind) {
            if(v.is_null()) return;
            const auto& target=p.assets.at(str(v.at("reference")));
            check(target.at("kind")==kind,"serialized asset reference has wrong kind");
        };
        for(auto& [id,n]:p.nodes) if(auto scripts=n.properties.if_contains("scripts")) {
            for(auto& script:scripts->as_array()) {
                const auto& fields=script.at("fields").as_object();
                validate_fields(fields);
                const auto& type=script.at("type");
                if(type=="EnemyFieldDirector") optional_asset(fields.at("layout"),"EnemyFieldLayout");
                if(type=="EnemySpawner" || type=="EnemyBase" || type=="MeleeEnemy" ||
                   type=="RangedEnemy" || type=="TrailGuardianEnemy")
                    optional_asset(fields.at("definition"),"EnemyDefinition");
            }
        }
        for(auto& a:p.assets) {
            auto& asset=a.value().as_object();
            if(auto fields=asset.if_contains("fields")) validate_fields(fields->as_object());
            if(asset.at("kind")=="EnemyDefinition") {
                auto& fields=asset.at("fields").as_object();
                const auto& prefab=fields.at("prefabKey");
                check(!blank_key(prefab) && p.prefabs.contains(str(prefab)),"enemy prefab key");
                const auto& projectile=fields.at("projectileKey");
                if(!blank_key(projectile)) check(p.prefabs.contains(str(projectile)),"enemy projectile key");
                const auto& graph=fields.at("behaviorGraph");
                if(!graph.is_null()) check(external.contains(str(graph.at("reference"))),"enemy behavior graph reference");
            } else if(asset.at("kind")=="EnemyFieldLayout") {
                for(auto& field:asset.at("fields").as_object()) {
                    if(std::string_view(field.key()).ends_with(".definition")) optional_asset(field.value(),"EnemyDefinition");
                }
            }
        }
        if(const auto* layout=p.manifest.if_contains("defaultEnemyLayout"); layout && !layout->is_null())
            check(p.assets.at(str(*layout)).at("kind")=="EnemyFieldLayout","default enemy layout reference");
        return p;
    } catch(const std::exception& e) {throw std::runtime_error(dir.string()+": "+e.what());}
}
}
