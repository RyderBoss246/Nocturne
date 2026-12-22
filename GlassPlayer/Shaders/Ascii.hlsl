// ps_2_0
// Draws a grid of characters. Cells (s0): one dot per character: its colour, and in alpha which character.
// Glyphs (s1): all characters in 16 rows of 16. Version 2 also runs without a graphics card.

sampler2D Cells : register(s0);
sampler2D Glyphs : register(s1);
float4 Grid : register(c0);     // characters across and down (with fractions), 1 / columns, 1 / rows
float4 From : register(c1);     // where the picture starts in the grid, so that its last row is a whole one

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float2 at = uv * Grid.xy + From.xy;
    float2 cell = floor(at);
    float4 c = tex2D(Cells, (cell + .5) * Grid.zw);
    float index = floor(c.a * 255 + .5);
    float row = floor(index / 16);
    float ink = tex2D(Glyphs, (float2(index - row * 16, row) + at - cell) / 16).a;
    return float4(c.rgb * ink, 0); // no alpha: it adds its light to whatever is behind it
}
