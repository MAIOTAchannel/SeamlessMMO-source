using UnityEngine;

/// <summary>粒子種別ごとの視覚パラメータ。演出の調整を描画ライフサイクルから分離します。</summary>
internal static class GameplayParticleCatalog
{
    internal enum VisualForm { Disc, Spark, Streak, Mote, Puff, Chip, Flame }

    internal readonly struct Style
    {
        internal readonly int ParticleCount;
        internal readonly float MinLifetime;
        internal readonly float MaxLifetime;
        internal readonly float MinSpeed;
        internal readonly float MaxSpeed;
        internal readonly float MinSize;
        internal readonly float MaxSize;
        internal readonly float Spread;
        internal readonly float VerticalMin;
        internal readonly float VerticalMax;
        internal readonly float Radius;
        internal readonly float Angle;
        internal readonly ParticleSystemShapeType Shape;
        internal readonly Color StartColor;
        internal readonly Color EndColor;
        internal readonly bool IsEnvironment;
        internal readonly VisualForm Form;

        internal Style(
            int particleCount, float minLifetime, float maxLifetime, float minSpeed, float maxSpeed,
            float minSize, float maxSize, float spread, float verticalMin, float verticalMax,
            float radius, float angle, ParticleSystemShapeType shape, Color startColor, Color endColor,
            bool isEnvironment = false, VisualForm form = VisualForm.Disc)
        {
            ParticleCount = particleCount;
            MinLifetime = minLifetime;
            MaxLifetime = maxLifetime;
            MinSpeed = minSpeed;
            MaxSpeed = maxSpeed;
            MinSize = minSize;
            MaxSize = maxSize;
            Spread = spread;
            VerticalMin = verticalMin;
            VerticalMax = verticalMax;
            Radius = radius;
            Angle = angle;
            Shape = shape;
            StartColor = startColor;
            EndColor = endColor;
            IsEnvironment = isEnvironment;
            Form = form;
        }
    }

    internal static bool TryGet(GameplayParticleKind kind, out Style style)
    {
        Color transparent(Color color) => new(color.r, color.g, color.b, 0f);
        switch (kind)
        {
            case GameplayParticleKind.Hit:
                style = new Style(9, .16f, .38f, 2f, 5f, .05f, .13f, .45f, .3f, 1.1f, .04f, 24f, ParticleSystemShapeType.Cone, new Color(1f, .50f, .16f, .92f), transparent(new Color(1f, .16f, .06f)), form: VisualForm.Spark);
                return true;
            case GameplayParticleKind.Slash:
                style = new Style(12, .18f, .42f, 3f, 7f, .06f, .16f, .30f, .05f, .65f, .08f, 14f, ParticleSystemShapeType.Cone, new Color(.94f, .98f, 1f, .86f), transparent(new Color(.23f, .73f, 1f)), form: VisualForm.Streak);
                return true;
            case GameplayParticleKind.Guard:
                style = new Style(14, .32f, .62f, 1f, 3f, .07f, .18f, .55f, .4f, 1.35f, .12f, 48f, ParticleSystemShapeType.Hemisphere, new Color(.28f, .86f, 1f, .80f), transparent(new Color(.20f, .42f, 1f)));
                return true;
            case GameplayParticleKind.Heal:
                style = new Style(16, .45f, .90f, .45f, 1.65f, .06f, .16f, .38f, .8f, 2.25f, .18f, 26f, ParticleSystemShapeType.Circle, new Color(.45f, 1f, .58f, .78f), transparent(new Color(.92f, 1f, .48f)), form: VisualForm.Mote);
                return true;
            case GameplayParticleKind.Death:
                style = new Style(28, .55f, 1.15f, 1.4f, 4.5f, .08f, .26f, .9f, .35f, 2.25f, .22f, 54f, ParticleSystemShapeType.Hemisphere, new Color(1f, .43f, .17f, .82f), transparent(new Color(.18f, .16f, .20f)), form: VisualForm.Spark);
                return true;
            case GameplayParticleKind.GatherHerb:
                style = new Style(10, .45f, .90f, .3f, 1.45f, .06f, .15f, .42f, .45f, 1.65f, .16f, 34f, ParticleSystemShapeType.Circle, new Color(.43f, .88f, .28f, .72f), transparent(new Color(.78f, 1f, .40f)));
                return true;
            case GameplayParticleKind.GatherOre:
                style = new Style(12, .28f, .64f, 1.1f, 3.1f, .05f, .13f, .50f, .2f, 1.25f, .11f, 40f, ParticleSystemShapeType.Cone, new Color(1f, .75f, .25f, .90f), transparent(new Color(1f, .28f, .06f)), form: VisualForm.Spark);
                return true;
            case GameplayParticleKind.GatherWood:
                style = new Style(10, .42f, .85f, .7f, 2.1f, .07f, .17f, .62f, .18f, 1.05f, .14f, 38f, ParticleSystemShapeType.Cone, new Color(.62f, .35f, .13f, .78f), transparent(new Color(.30f, .16f, .07f)));
                return true;
            case GameplayParticleKind.FootDust:
                style = new Style(6, .38f, .76f, .25f, 1.05f, .08f, .20f, .56f, .03f, .42f, .10f, 72f, ParticleSystemShapeType.Circle, new Color(.70f, .62f, .49f, .42f), transparent(new Color(.48f, .43f, .36f)));
                return true;
            case GameplayParticleKind.FootSplash:
                style = new Style(10, .25f, .62f, 1.1f, 2.75f, .05f, .14f, .62f, .35f, 1.45f, .10f, 65f, ParticleSystemShapeType.Cone, new Color(.42f, .82f, 1f, .70f), transparent(new Color(.40f, .67f, .92f)));
                return true;
            case GameplayParticleKind.Landing:
                style = new Style(15, .30f, .70f, .7f, 2.5f, .07f, .21f, .92f, .04f, .72f, .20f, 78f, ParticleSystemShapeType.Circle, new Color(.72f, .65f, .52f, .56f), transparent(new Color(.35f, .32f, .26f)));
                return true;
            case GameplayParticleKind.LevelUp:
                style = new Style(24, .70f, 1.35f, .6f, 2.2f, .07f, .20f, .58f, 1.0f, 3.0f, .26f, 42f, ParticleSystemShapeType.Circle, new Color(1f, .87f, .28f, .95f), transparent(new Color(1f, .43f, .08f)), form: VisualForm.Mote);
                return true;
            case GameplayParticleKind.Fire:
                style = new Style(16, .45f, .85f, .15f, .45f, .10f, .24f, .18f, .4f, 1.2f, .16f, 28f, ParticleSystemShapeType.Cone, new Color(1f, .48f, .12f, .78f), transparent(new Color(.42f, .08f, .02f)), true, VisualForm.Flame);
                return true;
            case GameplayParticleKind.Smoke:
                style = new Style(12, 1.0f, 1.9f, .08f, .42f, .18f, .42f, .26f, .35f, .92f, .18f, 20f, ParticleSystemShapeType.Cone, new Color(.46f, .49f, .55f, .38f), transparent(new Color(.17f, .19f, .23f)), true, VisualForm.Puff);
                return true;
            case GameplayParticleKind.WaterMist:
                style = new Style(12, .72f, 1.40f, .16f, .65f, .12f, .32f, .50f, .45f, 1.35f, .20f, 38f, ParticleSystemShapeType.Circle, new Color(.67f, .90f, 1f, .38f), transparent(new Color(.45f, .74f, .92f)), true, VisualForm.Puff);
                return true;
            case GameplayParticleKind.Leaves:
                style = new Style(10, .85f, 1.60f, .22f, .80f, .10f, .23f, .75f, -.5f, -.15f, .34f, 80f, ParticleSystemShapeType.Circle, new Color(.48f, .78f, .22f, .74f), transparent(new Color(.82f, .50f, .12f)), true, VisualForm.Chip);
                return true;
            case GameplayParticleKind.Motes:
                style = new Style(8, 1.20f, 2.20f, .02f, .18f, .04f, .10f, .30f, .08f, .36f, .38f, 180f, ParticleSystemShapeType.Circle, new Color(.88f, .79f, .52f, .42f), transparent(new Color(.88f, .79f, .52f)), true, VisualForm.Mote);
                return true;
            default:
                style = default;
                return false;
        }
    }
}
