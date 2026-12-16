#version 450

layout(location = 1) in vec2 vUv;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color;                 // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
    float _distortionIntensity;  // @default = 0.018
    float _sheenIntensity;       // @default = 0.08
} u;

layout(set = 2, binding = 1) uniform sampler2D _DistortionTex;
layout(set = 2, binding = 2) uniform sampler2D _GrabDistortion;

vec2 flipV(vec2 c) { return vec2(c.x, 1.0 - c.y); }

void main()
{
    // Sample feathered radial pressure-wave ring mask (0 outside ring, smooth 0..1 crest along ring)
    float ring = texture(_DistortionTex, flipV(vUv)).r * u._Color.a;
    if (ring < 0.004)
        discard;

    vec2 centered = vUv * 2.0 - 1.0;
    float len = max(length(centered), 0.001);
    vec2 radialDir = centered / len;

    // Sample _GrabDistortion (captured at queue 3152, AFTER queue 3151 headlights, muzzle flashes, sparks & explosions!)
    // so the shockwave genuinely refracts headlight cones & fireballs instead of cutting them out!
    vec2 screenSize = vec2(textureSize(_GrabDistortion, 0));
    vec2 grabUv = gl_FragCoord.xy / screenSize;
    vec2 refractOffset = vec2(radialDir.x, -radialDir.y) * (ring * u._distortionIntensity);
    vec3 refracted = texture(_GrabDistortion, clamp(grabUv - refractOffset, vec2(0.001), vec2(0.999))).rgb;

    // Subtle compressed-air specular compression shimmer along the shock crest (preserves underlying light!)
    vec3 col = refracted * (1.0 + ring * u._sheenIntensity) + vec3(0.04, 0.045, 0.055) * (ring * u._sheenIntensity);
    // Smooth alpha feathering so outer/inner edges blend seamlessly with zero dark band
    float edgeAlpha = smoothstep(0.004, 0.16, ring);
    outColor = vec4(col, edgeAlpha);
}
