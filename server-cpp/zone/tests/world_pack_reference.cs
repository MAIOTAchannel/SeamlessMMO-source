using System;
using System.IO;
using System.Collections.Generic;
using F = ZoneWorldExporterFormat;
class ReferenceProducer
{
    static void Main(string[] args)
    {
        // Exercise the exact reference writer used for serialized Editor fields.
        var warnings=new List<string>();
        if(F.ReferenceField(null,false,true,"Systems._spawnPoint",warnings.Add)!=null || warnings.Count!=0)
            throw new Exception("Cleared marker must serialize as null");
        if(F.ReferenceField(null,true,false,"presentation",warnings.Add)!=null || warnings.Count!=1)
            throw new Exception("Unused missing reference must warn once");
        if(F.Json(F.ReferenceField("child",false,true,"target",warnings.Add))!="{\"reference\":\"child\"}")
            throw new Exception("Stable reference changed");
        try { F.ReferenceField(null,true,true,"layout",warnings.Add); throw new Exception("Broken gameplay reference accepted"); }
        catch(InvalidDataException) { }
        var dir=args[0];
        Directory.CreateDirectory(dir);
        var g=new F.Geometry();
        g.Add(1,1,12,w=>{w.Write(1f);w.Write(2f);w.Write(3f);});
        g.Add(2,1,12,w=>{w.Write(0);w.Write(0);w.Write(0);});
        g.Add(3,1,8,w=>{w.Write(0);w.Write(1);});
        g.Add(4,4,4,w=>{for(int i=0;i<4;i++)w.Write(0f);});
        g.Add(5,1,1,w=>w.Write((byte)1));
        var blobs=new List<object>();
        void Blob(string name,string type,int count,byte[] b)
        {
            File.WriteAllBytes(Path.Combine(dir,name),b);
            blobs.Add(new {name,type,count,size=b.Length,sha256=F.Digest(b)});
        }
        Blob("geometry.bin","geometry",g.Count,g.Bytes());
        var id=F.StableId("test",1,"0");
        var node=new {id,parent=(string)null,scope="Entity/Test",active=true,activeInHierarchy=true,layer=0,position=new[]{0,0,0},scale=new[]{1,1,1},rotation=new[]{0,0,0,1},matrix=new[]{1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1},shapes=new[]{new {id="shape",type="MeshCollider",material=(string)null,enabled=true,trigger=false,contactOffset=0.01f,data=new {mesh="m"}}}};
        var assets=new Dictionary<string,object>{{"m",new {kind="mesh",vertex=0,triangle=1,submesh=2}},{"t",new {kind="terrain",n=2,h=1,height=3,holes=4}}};
        string mode=args.Length>1?args[1]:"valid";
        if(mode!="valid" && mode!="broken-graph" && mode!="broken-placement") throw new ArgumentException(mode);
        assets.Add("enemy",new {kind="EnemyDefinition",fields=new {respawnDelaySec=1f,prefabKey="Entity/Test",projectileKey=(string)null,
            behaviorGraph=mode=="broken-graph"?new {reference="missing"}:null}});
        assets.Add("layout",new {kind="EnemyFieldLayout",fields=new Dictionary<string,object>{
            {"placements.Array.size",2},{"placements.Array.data[0].zoneIntId",21},{"placements.Array.data[0].definition",null},
            {"placements.Array.data[1].zoneIntId",23},{"placements.Array.data[1].label","guardian"},
            {"placements.Array.data[1].position",new[]{1f,2f,3f}},{"placements.Array.data[1].maxAlive",1},{"placements.Array.data[1].spawnRadius",0f},{"placements.Array.data[1].definition",new {reference=mode=="broken-placement"?"missing":"enemy"}}
        }});
        Blob("world.json","world",1,F.Utf8.GetBytes(F.Json(new {nodes=new[]{node},assets,prefabs=new Dictionary<string,string>{{"Entity/Test",id}}})));
        var manifest=F.Utf8.GetBytes(F.Json(new {schemaMajor=1,schemaMinor=0,toolVersion=1,editor="reference",coordinates="Unity LH Y-up metres",dependencies=Array.Empty<object>(),scenes=Array.Empty<object>(),blobs}));
        File.WriteAllBytes(Path.Combine(dir,"manifest.json"),manifest);
        Console.WriteLine(F.Digest(manifest));
    }
}
