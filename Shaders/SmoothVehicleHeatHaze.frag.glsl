#version 450

layout(location = 1) in vec2 vUv;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color;                 // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
    float _GameSeconds;          // global, published by RimWorld TickManager
    float _DistortionIntensity;  // @default = 0.0028
    float _WaveSpeed;            // @default = 0.65
    float _WaveScale;            // @default = 1.25
} u;

layout(set = 2, binding = 1) uniform sampler2D _MainTex;        // seamless RG refraction flow noise
layout(set = 2, binding = 2) uniform sampler2D _MaskTex;        // radial dome OR directional convective plume mask
layout(set = 2, binding = 3) uniform sampler2D _GrabDistortion; // post-glow scene capture at queue 3152

vec2 flipV(vec2 c) { return vec2(c.x, 1.0 - c.y); }

void main()
{
    vec2 uv = flipV(vUv);
    float mask = texture(_MaskTex, uv).r * u._Color.a;
    if (mask < 0.004)
        discard;

    // Dual-octave counter-scrolling convective flow along local +v (rising vertically at RotDeg=0
    // or aligned along the hot exhaust/barrel jet axis when rotated via EmitHeatPlume)
    float t = u._GameSeconds * u._WaveSpeed;
    vec2 n1 = texture(_MainTex, uv * vec2(0.95, 1.15) * u._WaveScale + vec2(0.0, -t * 0.24)).rg * 2.0 - 1.0;
    vec2 n2 = texture(_MainTex, uv * vec2(1.45, 1.75) * u._WaveScale + vec2(t * 0.06, -t * 0.38)).rg * 2.0 - 1.0;
    vec2 refractVec = n1 * 0.72 + n2 * 0.28;

    vec2 screenSize = vec2(textureSize(_GrabDistortion, 0));
    vec2 grabUv = gl_FragCoord.xy / screenSize;
    vec2 offset = vec2(refractVec.x, -refractVec.y) * (mask * u._DistortionIntensity);
    vec3 refracted = texture(_GrabDistortion, clamp(grabUv + offset, vec2(0.001), vec2(0.999))).rgb;

    // Subtle mirage shimmer modulation preserving HDR brightness without dark halos
    vec3 col = refracted * (1.0 + refractVec.x * mask * 0.016);
    float edgeAlpha = smoothstep(0.004, 0.18, mask);
    outColor = vec4(col, edgeAlpha);
}
