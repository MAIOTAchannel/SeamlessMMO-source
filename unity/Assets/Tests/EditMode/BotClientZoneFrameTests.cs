using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

[TestFixture]
public sealed class BotClientZoneFrameTests
{
    [Test]
    public void InvalidBindingFrame_DoesNotReplaceTheCurrentNonce()
    {
        GameObject host = new("BotClientZoneFrameTests");
        try
        {
            BotClient bot = host.AddComponent<BotClient>();
            SetPrivateField(bot, "_bindingNonce", "current-nonce");
            object invalid = CreateBinding(3, "boot-a", "invalid-nonce", 99, double.NaN, 0d, 0d);

            InvokePrivate(bot, "OnZoneTransferred", invalid, null);

            Assert.That(GetPrivateField<string>(bot, "_bindingNonce"), Is.EqualTo("current-nonce"));
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void FramePayload_RequiresANonEmptyCurrentNonce()
    {
        GameObject host = new("BotClientZoneFrameNonceTests");
        try
        {
            BotClient bot = host.AddComponent<BotClient>();
            Assert.That((bool)InvokePrivate(bot, "HasCurrentBindingNonce", string.Empty), Is.False);

            SetPrivateField(bot, "_bindingNonce", "current-nonce");
            Assert.That((bool)InvokePrivate(bot, "HasCurrentBindingNonce", "current-nonce"), Is.True);
            Assert.That((bool)InvokePrivate(bot, "HasCurrentBindingNonce", "retired-nonce"), Is.False);
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    private static T GetPrivateField<T>(object target, string fieldName) =>
        (T)target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(target);

    private static void SetPrivateField(object target, string fieldName, object value) =>
        target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(target, value);

    private static object InvokePrivate(object target, string methodName, params object[] arguments) =>
        target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(target, arguments);

    private static object CreateBinding(int zoneId, string bootLifecycleId, string bindingNonce,
        int coordinateProtocolVersion, double originX, double originY, double originZ)
    {
        System.Type type = typeof(BotClient).GetMethod("OnZoneTransferred", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetParameters()[0].ParameterType;
        object binding = System.Activator.CreateInstance(type);
        type.GetProperty("ZoneId")?.SetValue(binding, zoneId);
        type.GetProperty("BootLifecycleId")?.SetValue(binding, bootLifecycleId);
        type.GetProperty("BindingNonce")?.SetValue(binding, bindingNonce);
        type.GetProperty("CoordinateProtocolVersion")?.SetValue(binding, coordinateProtocolVersion);
        type.GetProperty("OriginX")?.SetValue(binding, originX);
        type.GetProperty("OriginY")?.SetValue(binding, originY);
        type.GetProperty("OriginZ")?.SetValue(binding, originZ);
        return binding;
    }
}
