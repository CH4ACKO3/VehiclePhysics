using System;

namespace CH4AcKO3.ImmersionCore.Fx
{
    public static class FxEasing
    {
        public static float Eval(FxEase ease, float t)
        {
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;

            switch (ease)
            {
                case FxEase.InQuad:
                    return t * t;
                case FxEase.OutQuad:
                {
                    float inv = 1f - t;
                    return 1f - inv * inv;
                }
                case FxEase.InOutQuad:
                    return t < 0.5f ? 2f * t * t : 1f - MathF.Pow(-2f * t + 2f, 2f) * 0.5f;
                case FxEase.InCubic:
                    return t * t * t;
                case FxEase.OutCubic:
                {
                    float inv = 1f - t;
                    return 1f - inv * inv * inv;
                }
                case FxEase.InOutCubic:
                    return t < 0.5f ? 4f * t * t * t : 1f - MathF.Pow(-2f * t + 2f, 3f) * 0.5f;
                case FxEase.OutExpo:
                    return 1f - MathF.Pow(2f, -10f * t);
                case FxEase.InExpo:
                    return MathF.Pow(2f, 10f * t - 10f);
                case FxEase.OutBack:
                {
                    const float c1 = 1.70158f;
                    const float c3 = c1 + 1f;
                    float tm1 = t - 1f;
                    return 1f + c3 * tm1 * tm1 * tm1 + c1 * tm1 * tm1;
                }
                case FxEase.OutElastic:
                {
                    const float c4 = (2f * MathF.PI) / 3f;
                    return MathF.Pow(2f, -10f * t) * MathF.Sin((t * 10f - 0.75f) * c4) + 1f;
                }
                case FxEase.Spring:
                {
                    float env = MathF.Exp(-6.5f * t);
                    return 1f - env * MathF.Cos(12.5f * t);
                }
                default:
                    return t;
            }
        }

        public static float EvaluateCurve4(in FxCurve4 c, float u)
        {
            if (c.Count == 0) return 1f;
            if (c.Count == 1) return c.V0;

            float x = Math.Clamp(u, 0f, 1f);
            if (c.Count == 2)
            {
                float e = Eval(c.Ease, x);
                return c.V0 + (c.V1 - c.V0) * e;
            }

            if (c.Count == 3)
            {
                if (x <= c.T1)
                {
                    float denom = MathF.Max(0.0001f, c.T1 - c.T0);
                    return c.V0 + (c.V1 - c.V0) * Eval(c.Ease, (x - c.T0) / denom);
                }
                float denom2 = MathF.Max(0.0001f, c.T2 - c.T1);
                return c.V1 + (c.V2 - c.V1) * Eval(c.Ease, (x - c.T1) / denom2);
            }

            if (x <= c.T1)
            {
                float d = MathF.Max(0.0001f, c.T1 - c.T0);
                return c.V0 + (c.V1 - c.V0) * Eval(c.Ease, (x - c.T0) / d);
            }
            if (x <= c.T2)
            {
                float d = MathF.Max(0.0001f, c.T2 - c.T1);
                return c.V1 + (c.V2 - c.V1) * Eval(c.Ease, (x - c.T1) / d);
            }
            float d3 = MathF.Max(0.0001f, c.T3 - c.T2);
            return c.V2 + (c.V3 - c.V2) * Eval(c.Ease, (x - c.T2) / d3);
        }

        public static void StepDecay(
            FxDecayMode mode,
            float dt,
            float paramA,
            float paramB,
            float coolMult,
            ref float energy,
            ref float energyVel)
        {
            if (dt <= 0f || mode == FxDecayMode.None)
            {
                return;
            }

            float effDt = dt * MathF.Max(0.05f, coolMult);
            switch (mode)
            {
                case FxDecayMode.Exponential:
                {
                    float halfLife = MathF.Max(0.05f, paramA);
                    energy *= MathF.Exp(-0.69314718f * effDt / halfLife);
                    break;
                }
                case FxDecayMode.Linear:
                {
                    float dur = MathF.Max(0.05f, paramA);
                    energy = MathF.Max(0f, energy - effDt / dur);
                    break;
                }
                case FxDecayMode.Spring:
                {
                    float stiffness = MathF.Max(0.2f, paramA);
                    float damping = MathF.Max(0.1f, paramB);
                    float accel = -stiffness * energy - damping * energyVel;
                    energyVel += accel * effDt;
                    energy += energyVel * effDt;
                    break;
                }
            }
        }
    }
}
