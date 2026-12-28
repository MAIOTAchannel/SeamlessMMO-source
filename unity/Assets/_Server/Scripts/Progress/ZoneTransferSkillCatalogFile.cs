using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using Seamless.ZoneTransfer;

namespace Seamless.ZoneProgress
{
    internal static class ZoneTransferSkillCatalogFile
    {
        [Serializable] private sealed class CatalogDocument { public SkillDocument[] skills; }
        [Serializable] private sealed class SkillDocument { public string id; public double cooldownSeconds; }

        internal static bool TryLoad(string path,out ITransferSkillCatalog catalog)
        {
            catalog=null;
            try
            {
                CatalogDocument document=JsonUtility.FromJson<CatalogDocument>(File.ReadAllText(path));
                if(document?.skills==null||document.skills.Length>256)return false;
                var entries=new List<TransferSkillCatalogEntry>(document.skills.Length);var ids=new HashSet<string>(StringComparer.Ordinal);
                foreach(SkillDocument skill in document.skills)
                {
                    if(skill==null||string.IsNullOrWhiteSpace(skill.id)||new UTF8Encoding(false,true).GetByteCount(skill.id)>128||!ids.Add(skill.id)||double.IsNaN(skill.cooldownSeconds)||double.IsInfinity(skill.cooldownSeconds)||skill.cooldownSeconds<0||skill.cooldownSeconds>3600)return false;
                    entries.Add(new TransferSkillCatalogEntry(skill.id,(long)Math.Ceiling(skill.cooldownSeconds*1000d)));
                }
                catalog=new TransferSkillCatalogSnapshot(entries);return true;
            }
            catch{return false;}
        }
    }
}
