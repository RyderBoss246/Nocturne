// ps_3_0
// "Valley": draws the landscape that ValleyShape.cs works out for every frame.
// Table (s0), upper half: for each direction (column) and distance (row), the highest point of the picture the ground has
// reached so far, for this column (red, green) and the next one (blue, alpha), 16 bits each.
// Lower half: the ground's light, how edge-on it is seen, and the last fold in front of it (the light it throws over its edge, and its step).

#define COLUMNS 256.0
#define STEPS 128.0

sampler2D Table : register(s0);
float4 View : register(c0);     // width, height, wash-out, loudness
float4 SkyTop : register(c1);
float4 Haze : register(c2);
float4 Deep : register(c3);
float4 Middle : register(c4);
float4 Crest : register(c5);
float4 Rim : register(c6);
float4 Wash : register(c7);
float4 Camera : register(c8);   // height, roll

float4 at(float column, float row) { return tex2Dlod(Table, float4((column + .5) / COLUMNS, (row + .5) / (2 * STEPS), 0, 0)); }

// the ground's edge at a distance, between two columns
float edge(float column, float row, float part)
{
    float4 e = at(column, row);
    return dot(e, float4((1 - part) * 65280, (1 - part) * 255, part * 65280, part * 255) / 65535);
}

float distance(float row) { return .8 + .035 * (exp2(row * .0408209) - 1) / .0287; } // the same numbers as in ValleyShape.cs

// light from the last two ridges in front, in one column: each throws some over its edge, less the higher a dot is above it
float spill(float column, float right, float4 last, float over, float part, float y)
{
    float4 before = at(column + right, STEPS + last.a * 255);
    float higher = max(0, (edge(column, min(before.a * 255 + 2, STEPS - 1), part) - y) * 2 * View.y);
    float4 fall = exp2(float4(over, over, higher, higher) * float4(-540, -100, -540, -100) / View.y);
    return last.b * dot(fall.xy, float2(.55, .45)) + before.b * dot(fall.zw, float2(.55, .45));
}

float3 surface(float2 uv, float z, float light, float edgeOn)
{
    float height = saturate((Camera.x - (uv.y - .30 - (uv.x - .5) * Camera.y) * z / .95 + 1.6) / 3.4);
    float3 c = Deep.rgb + (Middle.rgb - Deep.rgb) * height * .55 + (Crest.rgb - Deep.rgb) * saturate(light * 2);
    float shine = edgeOn * edgeOn * edgeOn * (.35 + .5 * View.w) * saturate((z - 1.5) / 3);  // seen edge-on, toward the top of a ridge, it shines
    return lerp(lerp(c, Crest.rgb, shine), Haze.rgb, saturate(pow(abs(z) / 42, 1.15)));           // and fades into the haze further out
}

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float across = uv.x * (COLUMNS - 1);
    float column = min(floor(across), COLUMNS - 2);
    float part = across - column;
    float y = (uv.y + .25) * .5; // the table's scale

    // the first distance whose ground reaches up to this dot, found by halving
    float k = 0;
    [unroll] for (int i = 64; i >= 1; i /= 2) k += edge(column, k + i - 1, part) > y ? i : 0;
    float here = edge(column, k, part), below = edge(column, max(k - 1, 0), part);
    float sky = here > y ? 1 : 0;
    float row = lerp(max(k - 1, 0), STEPS - 2, sky);
    float s = row + saturate(lerp((below - y) / max(below - here, .00001), 1, sky));

    // the ground there, blended between the four nearest places of the table
    float4 a0 = at(column, STEPS + row), a1 = at(column + 1, STEPS + row), b0 = at(column, STEPS + row + 1), b1 = at(column + 1, STEPS + row + 1);
    float2 g = lerp(lerp(a0.rg, a1.rg, part), lerp(b0.rg, b1.rg, part), s - row);
    float3 color = lerp(surface(uv, distance(s), g.r, g.g), lerp(SkyTop.rgb, Haze.rgb, saturate(uv.y / .30)), sky);

    // the ridge in front: its edge is smoothed over one dot, and light spills over it
    float4 f0 = sky > .5 ? b0 : a0, f1 = sky > .5 ? b1 : a1;
    // (looked up two steps behind the edge: by then the neighbouring column has reached its own edge too)
    float2 over = max(0, (float2(edge(column, min(f0.a * 255 + 2, STEPS - 1), part), edge(column, min(f1.a * 255 + 2, STEPS - 1), part)) - y) * 2 * View.y); // dots above it
    float fold = part < .5 ? f0.a * 255 : f1.a * 255;
    float2 r = lerp(at(column, STEPS + fold), at(column + 1, STEPS + fold), part).rg;
    color = lerp(color, surface(uv, distance(fold), r.r, r.g), saturate(1 - (part < .5 ? over.x : over.y)));
    float glow = lerp(spill(column, 0, f0, over.x, part, y), spill(column, 1, f1, over.y, part, y), part);
    color = lerp(color, Rim.rgb, saturate(glow * (.55 + .6 * View.w)));

    color = lerp(color, Wash.rgb, View.z);
    color += (frac(52.9829189 * frac(dot(uv * View.xy, float2(.06711056, .00583715)))) - .5) / 255; // breaks up colour bands
    return float4(color, 1);
}
