#version 450

// Single view/window-sized quad for ImmersionCore's 2.5D volumetric smoke & Navier-Stokes fluid field.
// Positions are transformed into RimWorld map-space (world.xz) so the fragment shader
// samples both sliding-window simulation textures and continuous world-space FBM noise.

layout(location = 0) in vec3 inPosition; // @vertex Position required

layout(push_constant) uniform Push { mat4 modelMatrix; } push;

layout(location = 0) out vec2 vWorld;

layout(set = 0, binding = 0) uniform VertexUniforms
{
    mat4 ViewProj;
} uVertex;

void main()
{
    vec4 world = push.modelMatrix * vec4(inPosition, 1.0);
    gl_Position = uVertex.ViewProj * world;
    vWorld = world.xz;
}
