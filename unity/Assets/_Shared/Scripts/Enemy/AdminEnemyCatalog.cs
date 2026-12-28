using System;
using System.Collections.Generic;
using UnityEngine;

public sealed class AdminEnemyCatalog : ScriptableObject
{
    public const string ResourcePath = "Admin/EnemyCatalog";
    [SerializeField] private EnemyDefinition[] _definitions = Array.Empty<EnemyDefinition>();
    public IReadOnlyList<EnemyDefinition> Definitions => _definitions;

    public bool TryGet(string id, out EnemyDefinition definition)
    {
        foreach (EnemyDefinition candidate in _definitions)
        {
            if (candidate != null && string.Equals(candidate.EnemyId, id, StringComparison.Ordinal))
            {
                definition = candidate;
                return true;
            }
        }
        definition = null;
        return false;
    }

#if UNITY_EDITOR
    public void ConfigureForEditor(EnemyDefinition[] definitions)
    {
        _definitions = definitions ?? Array.Empty<EnemyDefinition>();
    }
#endif
}
