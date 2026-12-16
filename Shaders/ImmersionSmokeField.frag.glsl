#version 450

// 2.5D Volumetric Optical-Depth & Navier-Stokes Smoke Field Shader (Waylith Vulkan GLSL 450).
//
// Texture channels (_GasTexCur / _GasTexPrev, 128x128 RGBA32 sliding window):
//   R = dark soot / heavy diesel exhaust / explosion smoke
//   G = dry soil / sand dust
//   B = bright white muzzle smoke & condensing steam
//   A = overhead roof-overflow haze
//
// Flow texture (_FlowTex, 128x128 RGBA32):
//   R = fluid velX encoded from [-12, +12] cells/s into [0, 1]
//   G = fluid velZ encoded from [-12, +12] cells/s into [0, 1]
//   B = scalar curl / vorticity encoded from [-6, +6] into [0, 1]
//
// Features:
//   * Temporal cross-fading between _GasTexPrev and _GasTexCur with sub-cell flow warp
//   * Animated Hoskins gradient FBM noise (zero grid or sprite-stamp silhouettes)
//   * Beer-Lambert optical depth (1.0 - exp(-opticalDensity))

layout(location = 0) in vec2 vWorld;
layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _SootColor;    // @default = vec4(0.11, 0.11, 0.12, 1.0)
    vec4 _DustColor;    // @default = vec4(0.64, 0.54, 0.40, 1.0)
    vec4 _SteamColor;   // @default = vec4(0.84, 0.87, 0.90, 1.0)
    vec4 _HazeColor;    // @default = vec4(0.46, 0.47, 0.50, 1.0)
    vec4 _SunColor;     // @default = vec4(1.0, 0.96, 0.90, 0.25) // rgb = sky tint * glow, a = ambient floor
    vec4 _WindowCur;    // @default = vec4(0.0078125, 0.0078125, 0.0, 0.0) // 1/GridSize, -origin/GridSize
    vec4 _WindowPrev;   // @default = vec4(0.0078125, 0.0078125, 0.0, 0.0)
    vec4 _Params;       // @default = vec4(1.0, 2.35, 0.92, 0.0) // fadeT, opticalGain, opacity, simClock
    vec4 _FluidParams;  // @default = vec4(1.0, 0.85, 0.38, 128.0) // isNavierStokes, flowWarp, noiseDetail, gridSize
    vec4 _WindDisplacement; // @default = vec4(0.0, 0.0, 0.0, 0.0)
} u;

layout(set = 2, binding = 1) uniform sampler2D _GasTexCur;  // @default = black
layout(set = 2, binding = 2) uniform sampler2D _GasTexPrev; // @default = black
layout(set = 2, binding = 3) uniform sampler2D _FlowTex;    // @default = black

// Hoskins hash: remains artifact-free at large world coordinates.
float hash21(vec2 p)
{
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

vec2 noiseGradient(vec2 p)
{
    float angle = hash21(p) * 6.2831853;
    return vec2(cos(angle), sin(angle));
}

float gradientNoise(vec2 p)
{
    vec2 i = floor(p);
    vec2 f = p - i;
    vec2 s = f * f * (3.0 - 2.0 * f);

    float a = dot(noiseGradient(i), f);
    float b = dot(noiseGradient(i + vec2(1.0, 0.0)), f - vec2(1.0, 0.0));
    float c = dot(noiseGradient(i + vec2(0.0, 1.0)), f - vec2(0.0, 1.0));
    float d = dot(noiseGradient(i + vec2(1.0, 1.0)), f - vec2(1.0, 1.0));

    return clamp(0.5 + 0.85 * mix(mix(a, b, s.x), mix(c, d, s.x), s.y), 0.0, 1.0);
}

float fbm(vec2 p, int octaves)
{
    float sum = 0.0;
    float amp = 0.5;
    float norm = 0.0;

    for (int i = 0; i < 4; i++)
    {
        if (i >= octaves)
        {
            break;
        }
        sum += amp * gradientNoise(p);
        norm += amp;
        p = vec2(p.x * 0.8 - p.y * 0.6, p.x * 0.6 + p.y * 0.8) * 2.03 + vec2(17.31, -9.73);
        amp *= 0.5;
    }

    return sum / max(norm, 1e-4);
}

// 3x3 binomial filter (1-2-1) to eliminate coarse grid diamond/corner artifacts.
vec4 reconstructGas(sampler2D tex, vec2 uv, vec2 offset)
{
    vec4 sum = texture(tex, uv) * 4.0;
    sum += (texture(tex, uv + vec2(offset.x, 0.0))
          + texture(tex, uv - vec2(offset.x, 0.0))
          + texture(tex, uv + vec2(0.0, offset.y))
          + texture(tex, uv - vec2(0.0, offset.y))) * 2.0;
    sum += texture(tex, uv + offset)
         + texture(tex, uv - offset)
         + texture(tex, uv + vec2(offset.x, -offset.y))
         + texture(tex, uv + vec2(-offset.x, offset.y));
    return sum * 0.0625;
}

void main()
{
    vec2 uvCur = vWorld * u._WindowCur.xy + u._WindowCur.zw;
    if (uvCur.x < 0.0 || uvCur.x > 1.0 || uvCur.y < 0.0 || uvCur.y > 1.0)
    {
        discard;
    }

    vec2 uvPrev = vWorld * u._WindowPrev.xy + u._WindowPrev.zw;
    vec2 prevValidVec = step(vec2(0.0), uvPrev) * step(uvPrev, vec2(1.0));
    float prevValid = prevValidVec.x * prevValidVec.y;

    float fade = clamp(u._Params.x, 0.0, 1.0);
    float gridSize = max(u._FluidParams.w, 16.0);
    float invGrid = 1.0 / gridSize;
    vec2 texelOffset = vec2(invGrid * 0.72);

    // Sample fluid velocity & vorticity for smooth sub-frame flow displacement.
    vec4 flowSample = texture(_FlowTex, clamp(uvCur, vec2(0.001), vec2(0.999)));
    vec2 flowVel = (flowSample.rg - 0.5) * 24.0;
    float flowCurl = (flowSample.b - 0.5) * 2.0;

    // Warp cur backward along velocity by (1 - fade) and prev forward by fade for seamless interpolation.
    float warpScale = u._FluidParams.y * invGrid * 0.045;
    vec2 uvCurWarped = clamp(uvCur - flowVel * ((1.0 - fade) * warpScale), vec2(0.001), vec2(0.999));
    vec2 uvPrevWarped = clamp(uvPrev + flowVel * (fade * warpScale), vec2(0.001), vec2(0.999));

    vec4 gasCur = reconstructGas(_GasTexCur, uvCurWarped, texelOffset);
    vec4 gasPrev = reconstructGas(_GasTexPrev, uvPrevWarped, texelOffset) * prevValid;
    vec4 gas = mix(gasPrev, gasCur, fade);

    float lowSum = gas.r + gas.g + gas.b;
    float totalDensity = lowSum + gas.a;
    if (totalDensity < 0.002)
    {
        discard;
    }

    // Animated Hoskins FBM noise carried by integrated wind + local fluid flow & curl.
    float t = u._Params.w;
    vec2 windDisp = u._WindDisplacement.xy;
    vec2 flowOffset = -windDisp - flowVel * 0.14;
    vec2 noiseCoord = vWorld * 0.42 + flowOffset * 0.42;

    float curlTwist = flowCurl * u._FluidParams.x * 0.35;
    vec2 warp = vec2(
        fbm(noiseCoord * 0.55 + vec2(11.7 + t * 0.04, -4.1), 2),
        fbm(noiseCoord * 0.55 + vec2(-5.3, 8.9 - t * 0.03), 2)) - 0.5;
    warp += vec2(-flowVel.y, flowVel.x) * (0.018 * curlTwist);

    float detailFbm = fbm(noiseCoord + warp * 0.95 + vec2(t * 0.05, -t * 0.035), 3);
    float mediumFbm = fbm(vWorld * 0.18 + flowOffset * 0.18 + vec2(5.1, -2.7), 2);
    float patchMask = fbm(vWorld * 0.075 - windDisp * 0.06 + vec2(3.7, -6.4), 2);

    // Organic edge feathering so thin perimeter cells break into wispy tendrils rather than grid bands.
    float edgeMask = smoothstep(0.002, 0.16, totalDensity);
    float noiseGate = mix(0.32, 0.98, edgeMask);
    float bodyShape = (0.58 + 0.42 * mediumFbm * (0.78 + 0.44 * patchMask))
                    * mix(1.0, 0.72 + 0.56 * detailFbm, u._FluidParams.z * noiseGate);

    // Beer-Lambert optical depth opacity.
    float weightedDensity = lowSum + gas.a * 0.84;
    float opticalDensity = u._Params.y * pow(weightedDensity, 0.72) * bodyShape;
    float alpha = 1.0 - exp(-opticalDensity);
    alpha = clamp(alpha * u._Params.z, 0.0, 0.94);

    if (alpha < 0.003)
    {
        discard;
    }

    // Channel palette mix.
    float invTotal = 1.0 / max(totalDensity, 1e-4);
    vec3 albedo = (gas.r * u._SootColor.rgb
                 + gas.g * u._DustColor.rgb
                 + gas.b * u._SteamColor.rgb
                 + gas.a * u._HazeColor.rgb) * invTotal;

    // Self-shadowing in dense cores + subtle swirl contrast in turbulent Navier-Stokes eddies.
    float coreDarken = clamp(weightedDensity * 1.15, 0.0, 1.0);
    albedo = mix(albedo * 1.06, albedo * 0.76, coreDarken * 0.42);
    albedo *= mix(1.0, 0.90 + 0.20 * detailFbm, 0.65);

    // Ambient sky/sun illumination (with night floor so dark smoke still reads faintly against terrain).
    vec3 finalColor = albedo * (u._SunColor.rgb + vec3(u._SunColor.a));
    outColor = vec4(clamp(finalColor, vec3(0.0), vec3(2.2)), alpha);
}
