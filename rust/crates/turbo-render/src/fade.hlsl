Texture2D<float4> outgoing : register(t0);
Texture2D<float4> incoming : register(t1);
cbuffer Fade : register(b0) { float weight; };

float4 vertex(uint id : SV_VertexID) : SV_Position {
    return float4(id == 2 ? 3 : -1, id == 1 ? 3 : -1, 0, 1);
}
float4 pixel(float4 pos : SV_Position) : SV_Target {
    int3 at = int3(pos.xy, 0);
    return float4(lerp(outgoing.Load(at).rgb, incoming.Load(at).rgb, weight), 1);
}
