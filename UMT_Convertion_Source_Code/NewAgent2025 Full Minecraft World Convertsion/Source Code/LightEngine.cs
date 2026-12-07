using System;
using System.Collections.Generic;

namespace ConsoleNbtConverter
{
    /// <summary>What the light engine needs to know about one converted chunk: per tile its opacity and the light it gives off.</summary>
    public sealed class ChunkLightInfo
    {
        /// <summary>Height of the stored part: every tile at y >= Top is air.</summary>
        public int Top;
        /// <summary>Props[(x * 16 + z) * Top + y]: low nibble = opacity (0 - 15), high nibble = light given off (0 - 15).</summary>
        public byte[] Props;
    }

    /// <summary>
    /// Sky light, block light and height map for a console chunk, calculated from the CONVERTED blocks with the
    /// rules of the console's (Java 1.12) light engine. Java's own light data is not used: 1.14+ worlds often do
    /// not store it at all, and it would describe Java blocks that are air on the console.
    ///
    /// A chunk is lit together with its 8 neighbours. Light travels at most 15 tiles, so everything that can reach
    /// the chunk lies inside that 3 x 3 area and the result has no seams or dark patches at chunk borders.
    /// </summary>
    public static class LightEngine
    {
        private static readonly byte[] Opacity = new byte[2048];
        private static readonly byte[] Emission = new byte[2048];

        /// <summary>Light levels a water tile takes away (Java 1.12 / console value).</summary>
        public const int WaterOpacity = 3;

        static LightEngine()
        {
            // Everything is a solid, light blocking cube unless listed here (console block ids = Java 1.12 ids).
            // Slabs, stairs, farmland and grass path are deliberately NOT listed: the game stores them as opaque.
            for (int i = 0; i < Opacity.Length; i++) Opacity[i] = 15;

            int[] clear =
            {
                0, 6, 10, 11, 20, 26, 27, 28, 29, 31, 32, 33, 34, 36, 37, 38, 39, 40, 50, 51, 52, 54, 55, 59, 63, 64, 65, 66, 68, 69,
                70, 71, 72, 75, 76, 77, 78, 81, 83, 85, 90, 92, 93, 94, 95, 96, 101, 102, 104, 105, 106, 107, 111, 113, 115, 116,
                117, 118, 119, 120, 122, 127, 130, 131, 132, 138, 139, 140, 141, 142, 143, 144, 145, 146, 147, 148, 149, 150,
                151, 154, 157, 160, 165, 166, 167, 171, 175, 176, 177, 178, 183, 184, 185, 186, 187, 188, 189, 190, 191, 192,
                193, 194, 195, 196, 197, 198, 199, 200, 207, 209, 217,
                219, 220, 221, 222, 223, 224, 225, 226, 227, 228, 229, 230, 231, 232, 233, 234,
                // Update Aquatic blocks
                256, 258, 263, 264, 265, 266, 267, 268, 270, 271, 274, 275, 276, 277, 278, 279,
                301, 302, 303, 304, 305, 306, 307, 308, 309, 310
            };
            foreach (int id in clear) Opacity[id] = 0;

            Opacity[18] = 1; Opacity[161] = 1;      // leaves
            Opacity[30] = 1;                        // cobweb
            Opacity[8] = WaterOpacity; Opacity[9] = WaterOpacity; Opacity[272] = WaterOpacity;   // water, bubble column
            Opacity[79] = 3; Opacity[212] = 3;      // ice, frosted ice

            Emission[10] = 15; Emission[11] = 15;   // lava
            Emission[39] = 1;                       // brown mushroom
            Emission[50] = 14;                      // torch
            Emission[51] = 15;                      // fire
            Emission[62] = 13;                      // lit furnace
            Emission[74] = 9;                       // lit redstone ore
            Emission[76] = 7;                       // redstone torch
            Emission[89] = 15;                      // glowstone
            Emission[90] = 11;                      // nether portal
            Emission[91] = 15;                      // jack o'lantern
            Emission[94] = 9;                       // powered repeater
            Emission[117] = 1;                      // brewing stand
            Emission[119] = 15;                     // end portal
            Emission[120] = 1;                      // end portal frame
            Emission[122] = 1;                      // dragon egg
            Emission[124] = 15;                     // lit redstone lamp
            Emission[130] = 7;                      // ender chest
            Emission[138] = 15;                     // beacon
            Emission[150] = 9;                      // powered comparator
            Emission[169] = 15;                     // sea lantern
            Emission[198] = 14;                     // end rod
            Emission[209] = 15;                     // end gateway
            Emission[213] = 3;                      // magma
            Emission[256] = 15;                     // conduit
        }

        /// <summary>Reads opacity / emission of every tile of a console Blocks array (index ((x * 16 + z) * 256 + y) * 2).</summary>
        public static ChunkLightInfo Extract(byte[] blocks)
        {
            int top = 0;
            for (int column = 0; column < 256 && top < 256; column++)
            {
                int o = column * 512;
                for (int y = 255; y >= top; y--)
                    if (blocks[o + y * 2] != 0 || blocks[o + y * 2 + 1] != 0) { top = y + 1; break; }
            }

            ChunkLightInfo info = new ChunkLightInfo { Top = top, Props = new byte[256 * top] };
            for (int column = 0; column < 256; column++)
            {
                int src = column * 512, dst = column * top;
                for (int y = 0; y < top; y++)
                {
                    int value = blocks[src + y * 2] | (blocks[src + y * 2 + 1] << 8);
                    if (value == 0) continue;
                    int id = (value >> 4) & 0x7FF, data = value & 15;
                    bool water = (value & 0x8000) != 0;

                    int opacity = Opacity[id], emission = Emission[id];
                    if (water && opacity < WaterOpacity) opacity = WaterOpacity;       // a waterlogged tile is at least as dark as water
                    if (id == 271) emission = water ? 6 + 3 * (data & 3) : 0;          // sea pickles only glow under water
                    info.Props[dst + y] = (byte)(opacity | (emission << 4));
                }
            }
            return info;
        }

        // work buffers, reused for every chunk
        private const int W = 48;
        private static byte[] _opacity = new byte[0], _sky = new byte[0], _block = new byte[0];
        private static int[] _queue = new int[1 << 16];
        private static readonly int[] _height = new int[W * W];

        /// <summary>
        /// Lights the centre chunk of a 3 x 3 neighbourhood. 'area[(dx + 1) * 3 + (dz + 1)]' is the chunk at that
        /// offset, or null when the world has no chunk there (nothing shines in from it).
        /// Output layout (as the console stores it): one nibble per tile, nibble index (x * 16 + z) * 128 + (y % 128),
        /// low nibble first, tiles with y >= 128 in the second half of the array. heightMap[z * 16 + x].
        /// </summary>
        public static void Compute(ChunkLightInfo[] area, bool hasSky, out byte[] skyLight, out byte[] blockLight, out byte[] heightMap)
        {
            int maxTop = 0;
            foreach (ChunkLightInfo c in area) if (c != null && c.Top > maxTop) maxTop = c.Top;
            int G = Math.Min(256, maxTop + 16);                 // nothing above this can be anything but open sky
            int cells = W * W * G;
            if (_opacity.Length < cells) { _opacity = new byte[cells]; _sky = new byte[cells]; _block = new byte[cells]; }
            Array.Clear(_sky, 0, cells);
            Array.Clear(_block, 0, cells);

            int queued = 0;
            for (int cxi = 0; cxi < 3; cxi++)
                for (int czi = 0; czi < 3; czi++)
                {
                    ChunkLightInfo c = area[cxi * 3 + czi];
                    for (int lx = 0; lx < 16; lx++)
                        for (int lz = 0; lz < 16; lz++)
                        {
                            int gx = cxi * 16 + lx, gz = czi * 16 + lz;
                            int col = (gx * W + gz) * G;
                            if (c == null)
                            {
                                for (int y = 0; y < G; y++) _opacity[col + y] = 15;
                                _height[gx * W + gz] = G;
                                continue;
                            }
                            int src = (lx * 16 + lz) * c.Top, h = 0;
                            for (int y = 0; y < c.Top; y++)
                            {
                                byte p = c.Props[src + y];
                                _opacity[col + y] = (byte)(p & 15);
                                if ((p & 15) != 0) h = y + 1;
                                if (p >= 16)
                                {
                                    _block[col + y] = (byte)(p >> 4);
                                    queued = Push(queued, col + y);
                                }
                            }
                            for (int y = c.Top; y < G; y++) _opacity[col + y] = 0;
                            _height[gx * W + gz] = h;
                        }
                }

            Spread(_block, queued, G);

            if (hasSky)
            {
                queued = 0;
                for (int gx = 0; gx < W; gx++)
                    for (int gz = 0; gz < W; gz++)
                    {
                        int h = _height[gx * W + gz];
                        if (h >= G) continue;
                        int col = (gx * W + gz) * G;
                        for (int y = h; y < G; y++) _sky[col + y] = 15;

                        // only the part of the sky column that has something darker next to it needs spreading
                        int reach = h;
                        if (gx > 0) reach = Math.Max(reach, _height[(gx - 1) * W + gz]);
                        if (gx < W - 1) reach = Math.Max(reach, _height[(gx + 1) * W + gz]);
                        if (gz > 0) reach = Math.Max(reach, _height[gx * W + gz - 1]);
                        if (gz < W - 1) reach = Math.Max(reach, _height[gx * W + gz + 1]);
                        reach = Math.Min(reach, G - 1);
                        for (int y = h; y <= reach; y++) queued = Push(queued, col + y);
                    }
                Spread(_sky, queued, G);
            }

            skyLight = new byte[32768];
            blockLight = new byte[32768];
            heightMap = new byte[256];
            for (int x = 0; x < 16; x++)
                for (int z = 0; z < 16; z++)
                {
                    int col = ((x + 16) * W + (z + 16)) * G;
                    int h = _height[(x + 16) * W + (z + 16)];
                    heightMap[z * 16 + x] = (byte)Math.Min(255, h);
                    for (int y = 0; y < 256; y++)
                    {
                        int sky = y < G ? _sky[col + y] : (hasSky ? 15 : 0);
                        int block = y < G ? _block[col + y] : 0;
                        if (sky == 0 && block == 0) continue;
                        int nibble = (x * 16 + z) * 128 + (y & 127);
                        int at = (y >> 7) * 16384 + (nibble >> 1), shift = (nibble & 1) * 4;
                        skyLight[at] |= (byte)(sky << shift);
                        blockLight[at] |= (byte)(block << shift);
                    }
                }
        }

        private static int Push(int count, int cell)
        {
            if (count == _queue.Length) Array.Resize(ref _queue, _queue.Length * 2);
            _queue[count] = cell;
            return count + 1;
        }

        /// <summary>Flood fill: a tile gets the brightest neighbour's light minus its own opacity (at least 1).</summary>
        private static void Spread(byte[] light, int queued, int G)
        {
            int strideX = W * G, strideZ = G;
            int head = 0, tail = queued;
            // the queue is used as a growing list; every tile can only be raised 15 times, so it stays small
            while (head < tail)
            {
                int cell = _queue[head++];
                int level = light[cell];
                if (level <= 1) continue;

                int y = cell % G, column = cell / G, gz = column % W, gx = column / W;
                if (gx > 0) tail = Visit(light, cell - strideX, level, tail);
                if (gx < W - 1) tail = Visit(light, cell + strideX, level, tail);
                if (gz > 0) tail = Visit(light, cell - strideZ, level, tail);
                if (gz < W - 1) tail = Visit(light, cell + strideZ, level, tail);
                if (y > 0) tail = Visit(light, cell - 1, level, tail);
                if (y < G - 1) tail = Visit(light, cell + 1, level, tail);
            }
        }

        private static int Visit(byte[] light, int cell, int level, int tail)
        {
            int opacity = _opacity[cell];
            int value = level - (opacity == 0 ? 1 : opacity);
            if (value <= light[cell]) return tail;
            light[cell] = (byte)value;
            return value > 1 ? Push(tail, cell) : tail;
        }
    }
}
