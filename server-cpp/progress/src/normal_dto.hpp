#pragma once
#include <seamless/progress/json.hpp>
#include <boost/beast/core/string.hpp>
#include <boost/json.hpp>
#include <charconv>
#include <limits>

namespace seamless::progress::normal_dto {
using boost::json::object;
using boost::json::value;

// Bind only members of this request contract. ASP.NET's web options match
// names case-insensitively and accept quoted numbers.
inline bool bind(object& dto,const object& input) {
    for(const auto& [key,v]:input) for(auto& member:dto) {
        if(!boost::beast::iequals(member.key(),key)) continue;
        auto& dst=member.value();
        if(dst.is_string() || dst.is_null()) {
            if(!v.is_string() && !v.is_null()) return false;
            dst=v;
        } else if(dst.is_object()) {
            if(v.is_null()) dst=nullptr;
            else if(!v.is_object() || !bind(dst.as_object(),v.as_object())) return false;
        } else {
            std::int64_t n;
            if(v.is_int64()) n=v.as_int64();
            else if(v.is_string()) {
                const auto& s=v.as_string();
                auto end=s.data()+s.size(),begin=s.data();
                auto parsed=std::from_chars(begin,end,n);
                if(parsed.ec!=std::errc{} || parsed.ptr!=end) return false;
            } else return false;
            auto name=member.key();
            if((name=="ProtocolVersion" || name=="SlotIndex" || name=="LoadoutSlot" || name=="EquipmentSlot" || name=="CharacterClass") &&
               (n<std::numeric_limits<int32_t>::min() || n>std::numeric_limits<int32_t>::max())) return false;
            dst=n;
        }
        break;
    }
    return true;
}
inline bool bind(object& dto,const DtoValue& input) {
    const object defaults=dto;
    return bind_dto_object(input,[&](std::string_view name,const DtoValue& member) {
        for(const auto& [key,initial]:defaults) {
            if(!dto_name(name,key)) continue;
            auto& bound=dto.at(key);
            if(initial.is_object()) {
                if(member.is_null()) bound=nullptr;
                else {
                    auto nested=initial.as_object();
                    if(!bind(nested,member)) return false;
                    bound=std::move(nested);
                }
            } else if(initial.is_string() || initial.is_null()) {
                std::optional<std::string> text;
                if(!dto_string(member,text)) return false;
                bound=text?value(*text):value(nullptr);
            } else if(key=="ProtocolVersion" || key=="SlotIndex" || key=="LoadoutSlot" ||
                      key=="EquipmentSlot" || key=="CharacterClass") {
                std::int32_t number{};
                if(!dto_int32(member,number)) return false;
                bound=number;
            } else {
                std::int64_t number{};
                if(!dto_int64(member,number)) return false;
                bound=number;
            }
            break;
        }
        return true;
    });
}
inline bool read(std::string_view utf8,object& dto) {
    auto input=parse_dto_json(utf8);
    return input && bind(dto,*input);
}
inline object command() {
    return {{"CommandEpoch",0},{"Sequence",0},{"ExpectedProgressRevision",0},{"Operation",""},{"SlotIndex",-1},{"Count",0},
        {"ItemId",""},{"RecipeId",""},{"EquipmentSlot",-1},{"QuestId",""},{"SkillId",""},{"LoadoutSlot",-1},{"CharacterClass",-1},{"GatherNodeId",""}};
}
inline std::string text(const object& obj,std::string_view name) {
    const auto& v=obj.at(name);return v.is_string()?std::string(v.as_string()):"";
}
}
