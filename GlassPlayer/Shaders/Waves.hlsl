// ps_3_0
// "Waves": draws the three ribbons that WavesShape.cs works out for every frame.
// Table (s0), two rows per ribbon. First: its upper edge (red, green) and lower edge (blue, alpha), 16 bits each.
// Second: the beat passing there, how loud its part of the music is, and how the ribbon is turned.

#define COLUMNS 512.0
#define ROWS 8.0

sampler2D Table : register(s0);
float4 View : register(c0);     // width, height, seconds, daylight
float4 Month : register(c1);
float4 Now : register(c2);      // bass, middle, treble right now; overall loudness

static const float2 Bits = float2(65280.0 / 65535.0, 255.0 / 65535.0);

float4 at(float column, float row) { return tex2Dlod(Table, float4((column + .5) / COLUMNS, (row + .5) / ROWS, 0, 0)); }

float3 ribbon(float3 behind, float index, float column, float part, float2 uv, float3 cloth, float3 light, float unit)
{
    float4 a = at(column, index * 2), b = at(column + 1, index * 2);
    float2 e0 = float2(dot(a.rg, Bits), dot(a.ba, Bits)), e1 = float2(dot(b.rg, Bits), dot(b.ba, Bits));
    float2 edge = lerp(e0, e1, part) * 2 - .25;
    float2 off = abs(uv.y - edge) * View.y;
    float thick = edge.y - edge.x;
    float v = (uv.y - edge.x) / (abs(thick) < .0004 ? .0004 : thick);     // 0 at the first edge, 1 at the second
    float inside = saturate(min(uv.y - min(edge.x, edge.y), max(edge.x, edge.y) - uv.y) * View.y + .5);
    [branch] if (min(off.x, off.y) * (1 - inside) < 110 * unit)           // nothing of it reaches further than this
    {
        float3 more = lerp(at(column, index * 2 + 1), at(column + 1, index * 2 + 1), part).rgb; // beat, loudness, turn
        float beat = more.r;
        // distance to both edges in dots, measured straight across the line where it is steep
        float2 slope = (e1 - e0) * 2 * View.y * (COLUMNS - 1) / View.x;
        float2 across = rsqrt(1 + slope * slope);
        float2 dist = off * across, far = off * max(across, .7);
        float near = min(far.x, far.y);

        // a soft shadow sets it apart from what is behind it
        behind *= 1 - .55 * exp2(-near * (1 - inside) / (15 * unit)) * saturate(abs(thick) * 60);

        // the cloth: lit along a band that moves as the ribbon turns, darker on its back
        float turn = more.b * 2 - 1;
        float sheen = saturate(cos((v - .5 - turn * .35) * 2.6));
        sheen *= sheen * sheen;
        float face = turn > 0 ? 1 : .55;
        float3 color = lerp(cloth * .34, light, sheen * (.34 + .56 * beat) * face);
        // fine threads along it, which draw closer where it turns
        float gap = abs(thick) * View.y / 9;
        color += light * (saturate(1.1 - abs(frac(v * 9 + .5) - .5) * gap / unit) * saturate(gap / (3 * unit) - .4) * .22 * face);
        behind = lerp(behind, color, inside * (.62 + .25 * beat));

        // its edges: a crisp bright line, with a glow that swells with every beat
        float2 core = saturate((1.1 + .9 * beat) * unit + .5 - dist);
        behind += light * (exp2(-near / ((4 + 15 * beat) * unit)) * (.10 + .85 * beat) * .55);
        behind = lerp(behind, lerp(light, 1, .30 + .6 * beat), max(core.x, core.y * .72) * (.78 + .22 * beat));
    }
    return behind;
}

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float across = uv.x * (COLUMNS - 1);
    float column = min(floor(across), COLUMNS - 2);
    float part = across - column;
    float unit = max(View.y / 1080, .75);     // lines keep their look at any size

    // this month's colour, deep enough for the ribbons to stand out
    float3 month = Month.rgb * View.w;
    float2 c = uv - float2(.5, .46);
    float3 color = lerp(month * .62, month * .10, smoothstep(0, 1, uv.y * .62 + dot(c, c) * 1.1));

    // specks of light drifting slowly in front of it
    float2 dots = uv * View.xy / unit;
    [unroll] for (int i = 0; i < 2; i++)
    {
        float2 p = float2(dots.x - View.z * (9 + 13 * i), dots.y + 6 * sin(View.z * .3 + dots.x * .004)) / (92 + 47 * i);
        float2 cell = floor(p);
        float3 r = frac(sin(float3(dot(cell, float2(127.1, 311.7)), dot(cell, float2(269.5, 183.3)), dot(cell, float2(419.2, 371.9))) + i * 7) * 43758.5453);
        float d = length((p - cell - .15 - .7 * r.xy) * (92 + 47 * i));
        color += saturate(1.5 + .5 * i - d) * (r.z > .55 ? 1 : 0) * (.20 + .25 * sin(View.z * (1 + r.x * 2) + r.y * 40) + .45 * Now.z) * (.35 + month);
    }

    float3 pale = lerp(Month.rgb, 1, .55), strong = lerp(Month.rgb, 1, .22);
    color = ribbon(color, 2, column, part, uv, strong, lerp(Month.rgb, 1, .78), unit * .85);
    color = ribbon(color, 1, column, part, uv, strong, pale, unit);
    color = ribbon(color, 0, column, part, uv, Month.rgb, lerp(Month.rgb, 1, .40), unit * 1.25);

    color += (frac(52.9829189 * frac(dot(uv * View.xy, float2(.06711056, .00583715)))) - .5) / 255; // breaks up colour bands
    return float4(color, 1);
}
