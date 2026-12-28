#include "seamless/zone/prefab_catalog.hpp"
#include <iostream>
int main(int argc,char** argv) {
    if(argc<2 || argc>3)return 2;
    try {
        auto p=seamless::zone::load_pack(argv[1]);
        if(argc==3 && !seamless::zone::lookup_prefab(p,argv[2]))return 1;
        std::cout<<"loaded "<<p.nodes.size()<<" nodes, "<<p.geometry.size()<<" chunks\n";
    } catch(const std::exception& e){std::cerr<<e.what()<<'\n';return 1;}
}

