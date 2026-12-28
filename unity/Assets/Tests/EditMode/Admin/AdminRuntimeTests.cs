using NUnit.Framework;
using UnityEngine;

public sealed class AdminRuntimeTests
{
    [Test]
    public void DefaultRuntimeTuning_DoesNotOverrideEnemyDefinitionValues()
    {
        EnemyRuntimeTuning value = EnemyRuntimeTuning.None.Clamp();

        Assert.That(value.MaxHealth, Is.EqualTo(-1));
        Assert.That(value.AttackDamage, Is.EqualTo(-1));
        Assert.That(value.MoveSpeed, Is.EqualTo(-1f));
        Assert.That(value.DetectionRadius, Is.EqualTo(-1f));
        Assert.That(value.ExperienceReward, Is.EqualTo(-1));
    }

    [TestCase(AdminBuiltinObjectFactory.CubeKey)]
    [TestCase(AdminBuiltinObjectFactory.SphereKey)]
    [TestCase(AdminBuiltinObjectFactory.CylinderKey)]
    public void BuiltinFactory_CreatesOnlyRegisteredPrimitiveWithRequestedTransform(string key)
    {
        var position = new Vector3(2f, 3f, 4f);
        var rotation = Quaternion.Euler(10f, 20f, 30f);
        var scale = new Vector3(2f, 3f, 4f);
        GameObject value = AdminBuiltinObjectFactory.Create(key, position, rotation, scale);
        try
        {
            Assert.That(value, Is.Not.Null);
            Assert.That(value.transform.position, Is.EqualTo(position));
            Assert.That(Quaternion.Angle(value.transform.rotation, rotation), Is.LessThan(0.001f));
            Assert.That(value.transform.localScale, Is.EqualTo(scale));
        }
        finally
        {
            Object.DestroyImmediate(value);
        }
    }

    [Test]
    public void BuiltinFactory_RejectsUnregisteredKey()
    {
        Assert.That(AdminBuiltinObjectFactory.Create("Admin/Builtin/Unsafe", Vector3.zero, Quaternion.identity, Vector3.one), Is.Null);
    }
}
