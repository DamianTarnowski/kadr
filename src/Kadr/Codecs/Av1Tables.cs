using System.IO.Compression;

namespace Kadr.Codecs;

/// <summary>
/// The tables of the AV1 specification. The large ones are in Av1.bin, made by eng/make_av1_tables.py. Sizes of blocks and of transforms have the numbers
/// the specification gives them: first the squares (blocks with the two halves around them), then the long ones.
/// </summary>
internal static class Av1Tables
{
    public const int Dct = 0, Identity = 9, BlockSizes = 22, Block8 = 3, Block64 = 12, Block128 = 15, Tx4 = 0, Tx32 = 3, Tx64 = 4;

    /// <summary>The width and height of blocks as powers of two of 4 pixels.</summary>
    public static ReadOnlySpan<byte> BlockWide => [0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4, 5, 5, 0, 2, 1, 3, 2, 4];

    /// <inheritdoc cref="BlockWide"/>
    public static ReadOnlySpan<byte> BlockHigh => [0, 1, 0, 1, 2, 1, 2, 3, 2, 3, 4, 3, 4, 5, 4, 5, 2, 0, 3, 1, 4, 2];

    /// <summary>The size of the parts for each of ten ways to divide a square block of 8, 16, 32, 64 or 128 pixels.</summary>
    public static ReadOnlySpan<byte> Parts =>
    [
        3, 6, 9, 12, 15,
        2, 5, 8, 11, 14,
        1, 4, 7, 10, 13,
        0, 3, 6, 9, 12,
        2, 5, 8, 11, 14,
        2, 5, 8, 11, 14,
        1, 4, 7, 10, 13,
        1, 4, 7, 10, 13,
        255, 17, 19, 21, 255,
        255, 16, 18, 20, 255,
    ];

    /// <summary>The largest transform of each block.</summary>
    public static ReadOnlySpan<byte> LargestTx => [0, 5, 6, 1, 7, 8, 2, 9, 10, 3, 11, 12, 4, 4, 4, 4, 13, 14, 15, 16, 17, 18];

    /// <summary>How many times the largest transform can be divided until it is 4×4.</summary>
    public static ReadOnlySpan<byte> TxDepth => [0, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4, 4, 4, 4, 2, 2, 3, 3, 4, 4];

    /// <summary>The width and height of transforms as powers of two.</summary>
    public static ReadOnlySpan<byte> TxWide => [2, 3, 4, 5, 6, 2, 3, 3, 4, 4, 5, 5, 6, 2, 4, 3, 5, 4, 6];

    /// <inheritdoc cref="TxWide"/>
    public static ReadOnlySpan<byte> TxHigh => [2, 3, 4, 5, 6, 3, 2, 4, 3, 5, 4, 6, 5, 4, 2, 5, 3, 6, 4];

    /// <summary>What each transform is divided into.</summary>
    public static ReadOnlySpan<byte> SmallerTx => [0, 0, 1, 2, 3, 0, 0, 1, 1, 2, 2, 3, 3, 5, 6, 7, 8, 9, 10];

    /// <summary>How far the rows of each transform are shifted down.</summary>
    public static ReadOnlySpan<byte> RowShift => [0, 1, 2, 2, 2, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2];

    /// <summary>The kind of transform for the colours, by the way they are predicted.</summary>
    public static ReadOnlySpan<byte> ModeTx => [0, 1, 2, 0, 3, 1, 2, 2, 1, 3, 1, 2, 3, 0];

    /// <summary>The kinds of transform a block predicted from its neighbours can choose from: seven, or five.</summary>
    public static ReadOnlySpan<byte> IntraTx7 => [9, 0, 10, 11, 3, 1, 2];

    /// <inheritdoc cref="IntraTx7"/>
    public static ReadOnlySpan<byte> IntraTx5 => [9, 0, 3, 1, 2];

    /// <summary>The kinds of transform a copied block can choose from: sixteen, or twelve.</summary>
    public static ReadOnlySpan<byte> CopyTx16 => [9, 10, 11, 12, 13, 14, 15, 0, 1, 2, 4, 5, 3, 6, 7, 8];

    /// <inheritdoc cref="CopyTx16"/>
    public static ReadOnlySpan<byte> CopyTx12 => [9, 10, 11, 0, 1, 2, 4, 5, 3, 6, 7, 8];

    /// <summary>The groups of ways of prediction that tell which way comes next.</summary>
    public static ReadOnlySpan<byte> ModeContext => [0, 1, 2, 3, 4, 4, 4, 4, 3, 0, 1, 2, 0];

    public static ReadOnlySpan<byte> PaletteContext => [0, 0, 0, 0, 0, 4, 3, 2, 1];

    /// <summary>How the weights fall in smooth prediction, for 4, 8, 16, 32 and 64 pixels. Those for n pixels start at n - 4.</summary>
    public static ReadOnlySpan<byte> Smooth =>
    [
        255, 149, 85, 64, 255, 197, 146, 105, 73, 50, 37, 32, 255, 225, 196, 170, 145, 123, 102, 84, 68, 54, 43, 33, 26, 20, 17, 16, 255, 240, 225,
        210, 196, 182, 169, 157, 145, 133, 122, 111, 101, 92, 83, 74, 66, 59, 52, 45, 39, 34, 29, 25, 21, 17, 14, 12, 10, 9, 8, 8, 255, 248, 240,
        233, 225, 218, 210, 203, 196, 189, 182, 176, 169, 163, 156, 150, 144, 138, 133, 127, 121, 116, 111, 106, 101, 96, 91, 86, 82, 77, 73, 69, 65,
        61, 57, 54, 50, 47, 44, 41, 38, 35, 32, 29, 27, 25, 22, 20, 18, 16, 15, 13, 12, 10, 9, 8, 7, 6, 6, 5, 5, 4, 4, 4,
    ];

    /// <summary>The step along the edge for each angle, in 64ths of a pixel. Only every third or so is used.</summary>
    public static ReadOnlySpan<short> Steps => [0, 0, 0, 1023, 0, 0, 547, 0, 0, 372, 0, 0, 0, 0, 273, 0, 0, 215, 0, 0, 178, 0, 0, 151, 0, 0, 132, 0, 0, 116, 0, 0, 102, 0, 0, 0, 90, 0, 0, 80, 0, 0, 71, 0, 0, 64, 0, 0, 57, 0, 0, 51, 0, 0, 45, 0, 0, 0, 40, 0, 0, 35, 0, 0, 31, 0, 0, 27, 0, 0, 23, 0, 0, 19, 0, 0, 15, 0, 0, 0, 0, 11, 0, 0, 7, 0, 0, 3, 0, 0];

    /// <summary>For five ways of prediction from pixel to pixel: the weights of 7 neighbours for each of 8 pixels.</summary>
    public static ReadOnlySpan<sbyte> FilterTaps =>
    [
        -6, 10, 0, 0, 0, 12, 0, -5, 2, 10, 0, 0, 9, 0, -3, 1, 1, 10, 0, 7, 0, -3, 1, 1, 2, 10, 5, 0, -4, 6, 0, 0, 0, 2, 12, -3, 2, 6, 0, 0, 2, 9, -3, 2, 2, 6, 0, 2, 7, -3, 1, 2, 2, 6, 3, 5,
        -10, 16, 0, 0, 0, 10, 0, -6, 0, 16, 0, 0, 6, 0, -4, 0, 0, 16, 0, 4, 0, -2, 0, 0, 0, 16, 2, 0, -10, 16, 0, 0, 0, 0, 10, -6, 0, 16, 0, 0, 0, 6, -4, 0, 0, 16, 0, 0, 4, -2, 0, 0, 0, 16, 0, 2,
        -8, 8, 0, 0, 0, 16, 0, -8, 0, 8, 0, 0, 16, 0, -8, 0, 0, 8, 0, 16, 0, -8, 0, 0, 0, 8, 16, 0, -4, 4, 0, 0, 0, 0, 16, -4, 0, 4, 0, 0, 0, 16, -4, 0, 0, 4, 0, 0, 16, -4, 0, 0, 0, 4, 0, 16,
        -2, 8, 0, 0, 0, 10, 0, -1, 3, 8, 0, 0, 6, 0, -1, 2, 3, 8, 0, 4, 0, 0, 1, 2, 3, 8, 2, 0, -1, 4, 0, 0, 0, 3, 10, -1, 3, 4, 0, 0, 4, 6, -1, 2, 3, 4, 0, 4, 4, -1, 2, 2, 3, 4, 3, 3,
        -12, 14, 0, 0, 0, 14, 0, -10, 0, 14, 0, 0, 12, 0, -9, 0, 0, 14, 0, 11, 0, -8, 0, 0, 0, 14, 10, 0, -10, 12, 0, 0, 0, 0, 14, -9, 1, 12, 0, 0, 0, 12, -8, 0, 0, 12, 0, 1, 11, -7, 0, 0, 1, 12, 1, 9,
    ];

    /// <summary>Quantizers of the first number in a block for 8, 10 and 12 bits, 256 each.</summary>
    public static ReadOnlySpan<ushort> Dc =>
    [
        4, 8, 8, 9, 10, 11, 12, 12, 13, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 23, 24, 25, 26, 26, 27, 28, 29, 30, 31, 32, 32, 33, 34, 35, 36, 37,
        38, 38, 39, 40, 41, 42, 43, 43, 44, 45, 46, 47, 48, 48, 49, 50, 51, 52, 53, 53, 54, 55, 56, 57, 57, 58, 59, 60, 61, 62, 62, 63, 64, 65, 66,
        66, 67, 68, 69, 70, 70, 71, 72, 73, 74, 74, 75, 76, 77, 78, 78, 79, 80, 81, 81, 82, 83, 84, 85, 85, 87, 88, 90, 92, 93, 95, 96, 98, 99, 101,
        102, 104, 105, 107, 108, 110, 111, 113, 114, 116, 117, 118, 120, 121, 123, 125, 127, 129, 131, 134, 136, 138, 140, 142, 144, 146, 148, 150,
        152, 154, 156, 158, 161, 164, 166, 169, 172, 174, 177, 180, 182, 185, 187, 190, 192, 195, 199, 202, 205, 208, 211, 214, 217, 220, 223, 226,
        230, 233, 237, 240, 243, 247, 250, 253, 257, 261, 265, 269, 272, 276, 280, 284, 288, 292, 296, 300, 304, 309, 313, 317, 322, 326, 330, 335,
        340, 344, 349, 354, 359, 364, 369, 374, 379, 384, 389, 395, 400, 406, 411, 417, 423, 429, 435, 441, 447, 454, 461, 467, 475, 482, 489, 497,
        505, 513, 522, 530, 539, 549, 559, 569, 579, 590, 602, 614, 626, 640, 654, 668, 684, 700, 717, 736, 755, 775, 796, 819, 843, 869, 896, 925,
        955, 988, 1022, 1058, 1098, 1139, 1184, 1232, 1282, 1336, 4, 9, 10, 13, 15, 17, 20, 22, 25, 28, 31, 34, 37, 40, 43, 47, 50, 53, 57, 60, 64,
        68, 71, 75, 78, 82, 86, 90, 93, 97, 101, 105, 109, 113, 116, 120, 124, 128, 132, 136, 140, 143, 147, 151, 155, 159, 163, 166, 170, 174, 178,
        182, 185, 189, 193, 197, 200, 204, 208, 212, 215, 219, 223, 226, 230, 233, 237, 241, 244, 248, 251, 255, 259, 262, 266, 269, 273, 276, 280,
        283, 287, 290, 293, 297, 300, 304, 307, 310, 314, 317, 321, 324, 327, 331, 334, 337, 343, 350, 356, 362, 369, 375, 381, 387, 394, 400, 406,
        412, 418, 424, 430, 436, 442, 448, 454, 460, 466, 472, 478, 484, 490, 499, 507, 516, 525, 533, 542, 550, 559, 567, 576, 584, 592, 601, 609,
        617, 625, 634, 644, 655, 666, 676, 687, 698, 708, 718, 729, 739, 749, 759, 770, 782, 795, 807, 819, 831, 844, 856, 868, 880, 891, 906, 920,
        933, 947, 961, 975, 988, 1001, 1015, 1030, 1045, 1061, 1076, 1090, 1105, 1120, 1137, 1153, 1170, 1186, 1202, 1218, 1236, 1253, 1271, 1288,
        1306, 1323, 1342, 1361, 1379, 1398, 1416, 1436, 1456, 1476, 1496, 1516, 1537, 1559, 1580, 1601, 1624, 1647, 1670, 1692, 1717, 1741, 1766,
        1791, 1817, 1844, 1871, 1900, 1929, 1958, 1990, 2021, 2054, 2088, 2123, 2159, 2197, 2236, 2276, 2319, 2363, 2410, 2458, 2508, 2561, 2616,
        2675, 2737, 2802, 2871, 2944, 3020, 3102, 3188, 3280, 3375, 3478, 3586, 3702, 3823, 3953, 4089, 4236, 4394, 4559, 4737, 4929, 5130, 5347, 4,
        12, 18, 25, 33, 41, 50, 60, 70, 80, 91, 103, 115, 127, 140, 153, 166, 180, 194, 208, 222, 237, 251, 266, 281, 296, 312, 327, 343, 358, 374,
        390, 405, 421, 437, 453, 469, 484, 500, 516, 532, 548, 564, 580, 596, 611, 627, 643, 659, 674, 690, 706, 721, 737, 752, 768, 783, 798, 814,
        829, 844, 859, 874, 889, 904, 919, 934, 949, 964, 978, 993, 1008, 1022, 1037, 1051, 1065, 1080, 1094, 1108, 1122, 1136, 1151, 1165, 1179,
        1192, 1206, 1220, 1234, 1248, 1261, 1275, 1288, 1302, 1315, 1329, 1342, 1368, 1393, 1419, 1444, 1469, 1494, 1519, 1544, 1569, 1594, 1618,
        1643, 1668, 1692, 1717, 1741, 1765, 1789, 1814, 1838, 1862, 1885, 1909, 1933, 1957, 1992, 2027, 2061, 2096, 2130, 2165, 2199, 2233, 2267,
        2300, 2334, 2367, 2400, 2434, 2467, 2499, 2532, 2575, 2618, 2661, 2704, 2746, 2788, 2830, 2872, 2913, 2954, 2995, 3036, 3076, 3127, 3177,
        3226, 3275, 3324, 3373, 3421, 3469, 3517, 3565, 3621, 3677, 3733, 3788, 3843, 3897, 3951, 4005, 4058, 4119, 4181, 4241, 4301, 4361, 4420,
        4479, 4546, 4612, 4677, 4742, 4807, 4871, 4942, 5013, 5083, 5153, 5222, 5291, 5367, 5442, 5517, 5591, 5665, 5745, 5825, 5905, 5984, 6063,
        6149, 6234, 6319, 6404, 6495, 6587, 6678, 6769, 6867, 6966, 7064, 7163, 7269, 7376, 7483, 7599, 7715, 7832, 7958, 8085, 8214, 8352, 8492,
        8635, 8788, 8945, 9104, 9275, 9450, 9639, 9832, 10031, 10245, 10465, 10702, 10946, 11210, 11482, 11776, 12081, 12409, 12750, 13118, 13501,
        13913, 14343, 14807, 15290, 15812, 16356, 16943, 17575, 18237, 18949, 19718, 20521, 21387,
    ];

    /// <summary>Quantizers of all other numbers.</summary>
    public static ReadOnlySpan<ushort> Ac =>
    [
        4, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42,
        43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77,
        78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95, 96, 97, 98, 99, 100, 101, 102, 104, 106, 108, 110, 112, 114, 116,
        118, 120, 122, 124, 126, 128, 130, 132, 134, 136, 138, 140, 142, 144, 146, 148, 150, 152, 155, 158, 161, 164, 167, 170, 173, 176, 179, 182,
        185, 188, 191, 194, 197, 200, 203, 207, 211, 215, 219, 223, 227, 231, 235, 239, 243, 247, 251, 255, 260, 265, 270, 275, 280, 285, 290, 295,
        300, 305, 311, 317, 323, 329, 335, 341, 347, 353, 359, 366, 373, 380, 387, 394, 401, 408, 416, 424, 432, 440, 448, 456, 465, 474, 483, 492,
        501, 510, 520, 530, 540, 550, 560, 571, 582, 593, 604, 615, 627, 639, 651, 663, 676, 689, 702, 715, 729, 743, 757, 771, 786, 801, 816, 832,
        848, 864, 881, 898, 915, 933, 951, 969, 988, 1007, 1026, 1046, 1066, 1087, 1108, 1129, 1151, 1173, 1196, 1219, 1243, 1267, 1292, 1317, 1343,
        1369, 1396, 1423, 1451, 1479, 1508, 1537, 1567, 1597, 1628, 1660, 1692, 1725, 1759, 1793, 1828, 4, 9, 11, 13, 16, 18, 21, 24, 27, 30, 33, 37,
        40, 44, 48, 51, 55, 59, 63, 67, 71, 75, 79, 83, 88, 92, 96, 100, 105, 109, 114, 118, 122, 127, 131, 136, 140, 145, 149, 154, 158, 163, 168,
        172, 177, 181, 186, 190, 195, 199, 204, 208, 213, 217, 222, 226, 231, 235, 240, 244, 249, 253, 258, 262, 267, 271, 275, 280, 284, 289, 293,
        297, 302, 306, 311, 315, 319, 324, 328, 332, 337, 341, 345, 349, 354, 358, 362, 367, 371, 375, 379, 384, 388, 392, 396, 401, 409, 417, 425,
        433, 441, 449, 458, 466, 474, 482, 490, 498, 506, 514, 523, 531, 539, 547, 555, 563, 571, 579, 588, 596, 604, 616, 628, 640, 652, 664, 676,
        688, 700, 713, 725, 737, 749, 761, 773, 785, 797, 809, 825, 841, 857, 873, 889, 905, 922, 938, 954, 970, 986, 1002, 1018, 1038, 1058, 1078,
        1098, 1118, 1138, 1158, 1178, 1198, 1218, 1242, 1266, 1290, 1314, 1338, 1362, 1386, 1411, 1435, 1463, 1491, 1519, 1547, 1575, 1603, 1631,
        1663, 1695, 1727, 1759, 1791, 1823, 1859, 1895, 1931, 1967, 2003, 2039, 2079, 2119, 2159, 2199, 2239, 2283, 2327, 2371, 2415, 2459, 2507,
        2555, 2603, 2651, 2703, 2755, 2807, 2859, 2915, 2971, 3027, 3083, 3143, 3203, 3263, 3327, 3391, 3455, 3523, 3591, 3659, 3731, 3803, 3876,
        3952, 4028, 4104, 4184, 4264, 4348, 4432, 4516, 4604, 4692, 4784, 4876, 4972, 5068, 5168, 5268, 5372, 5476, 5584, 5692, 5804, 5916, 6032,
        6148, 6268, 6388, 6512, 6640, 6768, 6900, 7036, 7172, 7312, 4, 13, 19, 27, 35, 44, 54, 64, 75, 87, 99, 112, 126, 139, 154, 168, 183, 199,
        214, 230, 247, 263, 280, 297, 314, 331, 349, 366, 384, 402, 420, 438, 456, 475, 493, 511, 530, 548, 567, 586, 604, 623, 642, 660, 679, 698,
        716, 735, 753, 772, 791, 809, 828, 846, 865, 884, 902, 920, 939, 957, 976, 994, 1012, 1030, 1049, 1067, 1085, 1103, 1121, 1139, 1157, 1175,
        1193, 1211, 1229, 1246, 1264, 1282, 1299, 1317, 1335, 1352, 1370, 1387, 1405, 1422, 1440, 1457, 1474, 1491, 1509, 1526, 1543, 1560, 1577,
        1595, 1627, 1660, 1693, 1725, 1758, 1791, 1824, 1856, 1889, 1922, 1954, 1987, 2020, 2052, 2085, 2118, 2150, 2183, 2216, 2248, 2281, 2313,
        2346, 2378, 2411, 2459, 2508, 2556, 2605, 2653, 2701, 2750, 2798, 2847, 2895, 2943, 2992, 3040, 3088, 3137, 3185, 3234, 3298, 3362, 3426,
        3491, 3555, 3619, 3684, 3748, 3812, 3876, 3941, 4005, 4069, 4149, 4230, 4310, 4390, 4470, 4550, 4631, 4711, 4791, 4871, 4967, 5064, 5160,
        5256, 5352, 5448, 5544, 5641, 5737, 5849, 5961, 6073, 6185, 6297, 6410, 6522, 6650, 6778, 6906, 7034, 7162, 7290, 7435, 7579, 7723, 7867,
        8011, 8155, 8315, 8475, 8635, 8795, 8956, 9132, 9308, 9484, 9660, 9836, 10028, 10220, 10412, 10604, 10812, 11020, 11228, 11437, 11661, 11885,
        12109, 12333, 12573, 12813, 13053, 13309, 13565, 13821, 14093, 14365, 14637, 14925, 15213, 15502, 15806, 16110, 16414, 16734, 17054, 17390,
        17726, 18062, 18414, 18766, 19134, 19502, 19886, 20270, 20670, 21070, 21486, 21902, 22334, 22766, 23214, 23662, 24126, 24590, 25070, 25551,
        26047, 26559, 27071, 27599, 28143, 28687, 29247,
    ];

    /// <summary>The strengths of the self-guided filter: radius and strength of the first pass, then of the second.</summary>
    public static ReadOnlySpan<byte> SelfGuided =>
    [
        2, 12, 1, 4, 2, 15, 1, 6, 2, 18, 1, 8, 2, 21, 1, 9, 2, 24, 1, 10, 2, 29, 1, 11, 2, 36, 1, 12, 2, 45, 1, 13, 2, 56, 1, 14, 2, 68, 1, 15, 0, 0,
        1, 5, 0, 0, 1, 8, 0, 0, 1, 11, 0, 0, 1, 14, 2, 30, 0, 0, 2, 75, 0, 0,
    ];

    /// <summary>Eight weights for each of 64 places between two pixels, all with the other sign, since 128 is one too many for a signed byte.</summary>
    public static ReadOnlySpan<sbyte> Upscale =>
    [
        0, 0, 0, -128, 0, 0, 0, 0, 0, 0, 1, -128, -2, 1, 0, 0, 0, -1, 3, -127, -4, 2, -1, 0, 0, -1, 4, -127, -6, 3, -1, 0,
        0, -2, 6, -126, -8, 3, -1, 0, 0, -2, 7, -125, -11, 4, -1, 0, 1, -2, 8, -125, -13, 5, -2, 0, 1, -3, 9, -124, -15, 6, -2, 0,
        1, -3, 10, -123, -18, 6, -2, 1, 1, -3, 11, -122, -20, 7, -3, 1, 1, -4, 12, -121, -22, 8, -3, 1, 1, -4, 13, -120, -25, 9, -3, 1,
        1, -4, 14, -118, -28, 9, -3, 1, 1, -4, 15, -117, -30, 10, -4, 1, 1, -5, 16, -116, -32, 11, -4, 1, 1, -5, 16, -114, -35, 12, -4, 1,
        1, -5, 17, -112, -38, 12, -4, 1, 1, -5, 18, -111, -40, 13, -5, 1, 1, -5, 18, -109, -43, 14, -5, 1, 1, -6, 19, -107, -45, 14, -5, 1,
        1, -6, 19, -105, -48, 15, -5, 1, 1, -6, 19, -103, -51, 16, -5, 1, 1, -6, 20, -101, -53, 16, -6, 1, 1, -6, 20, -99, -56, 17, -6, 1,
        1, -6, 20, -97, -58, 17, -6, 1, 1, -6, 20, -95, -61, 18, -6, 1, 2, -7, 20, -93, -64, 18, -6, 2, 2, -7, 20, -91, -66, 19, -6, 1,
        2, -7, 20, -88, -69, 19, -6, 1, 2, -7, 20, -86, -71, 19, -6, 1, 2, -7, 20, -84, -74, 20, -7, 2, 2, -7, 20, -81, -76, 20, -7, 1,
        2, -7, 20, -79, -79, 20, -7, 2, 1, -7, 20, -76, -81, 20, -7, 2, 2, -7, 20, -74, -84, 20, -7, 2, 1, -6, 19, -71, -86, 20, -7, 2,
        1, -6, 19, -69, -88, 20, -7, 2, 1, -6, 19, -66, -91, 20, -7, 2, 2, -6, 18, -64, -93, 20, -7, 2, 1, -6, 18, -61, -95, 20, -6, 1,
        1, -6, 17, -58, -97, 20, -6, 1, 1, -6, 17, -56, -99, 20, -6, 1, 1, -6, 16, -53, -101, 20, -6, 1, 1, -5, 16, -51, -103, 19, -6, 1,
        1, -5, 15, -48, -105, 19, -6, 1, 1, -5, 14, -45, -107, 19, -6, 1, 1, -5, 14, -43, -109, 18, -5, 1, 1, -5, 13, -40, -111, 18, -5, 1,
        1, -4, 12, -38, -112, 17, -5, 1, 1, -4, 12, -35, -114, 16, -5, 1, 1, -4, 11, -32, -116, 16, -5, 1, 1, -4, 10, -30, -117, 15, -4, 1,
        1, -3, 9, -28, -118, 14, -4, 1, 1, -3, 9, -25, -120, 13, -4, 1, 1, -3, 8, -22, -121, 12, -4, 1, 1, -3, 7, -20, -122, 11, -3, 1,
        1, -2, 6, -18, -123, 10, -3, 1, 0, -2, 6, -15, -124, 9, -3, 1, 0, -2, 5, -13, -125, 8, -2, 1, 0, -1, 4, -11, -125, 7, -2, 0,
        0, -1, 3, -8, -126, 6, -2, 0, 0, -1, 3, -6, -127, 4, -1, 0, 0, -1, 2, -4, -127, 3, -1, 0, 0, 0, 1, -2, -128, 1, 0, 0,
    ];

    /// <summary>
    /// Where the probabilities of each kind of value start in <see cref="Start"/>. One set of them takes 2, 4, 8 or 16 places, the fewest that hold all
    /// values. Every place says how likely it is, out of 32,768, that the value is a later one; the last counts how often the set was used.
    /// </summary>
    public const int IntraCopy = 0, YMode = 2, UvMode = 402, UvModeCfl = 610, Angle = 818, Partition8 = 882, Partition16 = 898, TxSize8 = 1122, TxSize16 = 1128,
        TxSplit = 1164, FilterMode = 1206, Filter = 1214, Segment = 1258, Skip = 1282, VectorJoint = 1288, VectorClass = 1292, VectorSign = 1324, VectorBit = 1328,
        VectorFirst = 1368, PaletteYSize = 1372, PaletteUvSize = 1428, PaletteY = 1904, PaletteUv = 1946, DeltaQ = 1950, DeltaLf = 1954, IntraTx7Set = 1974,
        IntraTx5Set = 2182, CopyTx16Set = 2494, CopyTx12Set = 2526, CopyTx2Set = 2542, CflSign = 2550, CflAlpha = 2558, Wiener = 2654, SelfGuide = 2656,
        Restoration = 2658, Coefficients = 2662, NoneLeft = 2662, End16 = 2792, End32 = 2824, End64 = 2856, End128 = 2888, End256 = 2920, End512 = 2984,
        End1024 = 3016, EndExtra = 3048, DcSign = 3228, BaseEnd = 3240, Base = 3400, More = 5080, Total = 5920;

    /// <summary>Where the probabilities of the colours of a palette start, for 2 to 8 colours, first of the brightness.</summary>
    public static ReadOnlySpan<short> PaletteColours => [1484, 1494, 1514, 1534, 1574, 1614, 1654, 1694, 1704, 1724, 1744, 1784, 1824, 1864];

    /// <summary>How many sets there are of each kind and how many values each can have.</summary>
    private static ReadOnlySpan<short> Sets =>
    [
        1, 2, 25, 13, 13, 13, 13, 14, 8, 7, 4, 4, 4, 10, 4, 10, 4, 10, 4, 8, 3, 2, 3, 3, 3, 3, 3, 3, 21, 2, 1, 5, 22, 2, 3, 8, 3, 2, 1, 4, 2, 11, 1, 2, 1, 2,
        10, 2, 10, 2, 1, 2, 1, 2, 7, 7, 7, 7, 5, 2, 5, 3, 5, 4, 5, 5, 5, 6, 5, 7, 5, 8, 5, 2, 5, 3, 5, 4, 5, 5, 5, 6, 5, 7, 5, 8, 21, 2, 2, 2, 1, 4, 1, 4, 1, 4,
        1, 4, 1, 4, 1, 4, 26, 7, 39, 5, 2, 16, 1, 12, 4, 2, 1, 8, 6, 16, 1, 2, 1, 2, 1, 3, 65, 2, 4, 5, 4, 6, 4, 7, 4, 8, 4, 9, 2, 10, 2, 11, 90, 2, 6, 2, 40, 3,
        420, 4, 210, 4,
    ];

    private const int MatrixPart = 30 * (528 + 512), GrainPart = 2 * 2048, SetsOfAll = 61;

    private static byte[]? s_file;
    private static readonly ushort[]?[] s_starts = new ushort[4][];
    private static readonly byte[]?[] s_matrices = new byte[15 * 2 * 19][];
    private static readonly Av1Scan?[] s_scans = new Av1Scan[3 * 19];

    private static byte[] File
    {
        get
        {
            if (s_file is { } known) return known;
            using var packed = typeof(Av1Tables).Assembly.GetManifestResourceStream("Kadr.Av1.bin")!;
            using var stream = new DeflateStream(packed, CompressionMode.Decompress);
            using var all = new MemoryStream(60_000);
            stream.CopyTo(all);
            return s_file = all.ToArray();
        }
    }

    /// <summary>The probabilities a frame with this quantizer starts with. Shared, so not to be changed.</summary>
    public static ReadOnlySpan<ushort> Start(int quantizer)
    {
        var group = quantizer <= 20 ? 0 : quantizer <= 60 ? 1 : quantizer <= 120 ? 2 : 3;
        return s_starts[group] ??= Load(group);
    }

    private static ushort[] Load(int group)
    {
        var numbers = File.AsSpan(MatrixPart + GrainPart);
        var (half, from, to) = (numbers.Length / 2, 0, 0);
        var start = new ushort[Total];
        for (var i = 0; i < Sets.Length; i += 2)
        {
            var (count, values) = (Sets[i], Sets[i + 1]);
            if (i == 2 * SetsOfAll) from += group * ((half - from) / 4);
            for (var set = 0; set < count; set++, to += Places(values))
                for (var value = 0; value < values - 1; value++, from++) start[to + value] = (ushort)(numbers[from] | numbers[half + from] << 8);
        }
        return start;
    }

    /// <summary>How many places a set of probabilities for so many values takes.</summary>
    public static int Places(int values) => values <= 2 ? 2 : values <= 4 ? 4 : values <= 8 ? 8 : 16;

    /// <summary>Random numbers with the spread of film grain.</summary>
    public static short[] GrainNumbers()
    {
        var file = File.AsSpan(MatrixPart, GrainPart);
        var numbers = new short[2048];
        for (var i = 0; i < numbers.Length; i++) numbers[i] = (short)((file[i] | file[2048 + i] << 8) << 2);
        return numbers;
    }

    /// <summary>How much finer or coarser each number of a block is, in 32nds, row by row.</summary>
    public static byte[] Matrix(int level, bool colour, int tx)
    {
        var place = (level * 2 + (colour ? 1 : 0)) * 19 + tx;
        return s_matrices[place] ??= Thinned(level * 2 + (colour ? 1 : 0), tx);
    }

    /// <summary>The file has the matrices for 32×32 and 32×16. All others are every second, fourth or eighth number of those, also turned on their side.</summary>
    private static byte[] Thinned(int which, int tx)
    {
        var file = File.AsSpan(which * (528 + 512), 528 + 512);
        var (wide, high) = (Math.Min(32, 1 << TxWide[tx]), Math.Min(32, 1 << TxHigh[tx]));
        var full = new byte[32 * 32];
        for (int y = 0, from = wide == high ? 0 : 528; y < (wide == high ? 32 : 16); y++)
        {
            byte value = 0;
            for (var x = 0; x < (wide == high ? y + 1 : 32); x++)
            {
                value += file[from++];
                full[y * 32 + x] = value;
                if (wide == high) full[x * 32 + y] = value;
            }
        }
        var (stepX, stepY) = ((wide >= high ? 32 : 16) / wide, (high >= wide ? 32 : 16) / high);
        var matrix = new byte[wide * high];
        for (var y = 0; y < high; y++)
            for (var x = 0; x < wide; x++)
            {
                var (fromX, fromY) = (x * stepX + (stepX + 1) / 2 - 1, y * stepY + (stepY + 1) / 2 - 1);
                matrix[y * wide + x] = wide >= high ? full[fromY * 32 + fromX] : full[fromX * 32 + fromY];
            }
        return matrix;
    }

    /// <summary>The order of the numbers in a block. <paramref name="kind"/> is the kind of transform.</summary>
    public static Av1Scan Scan(int tx, int kind)
    {
        var direction = kind < 10 ? 0 : (kind & 1) == 1 ? 1 : 2;
        return s_scans[direction * 19 + tx] ??= new Av1Scan(tx, direction);
    }
}

/// <summary>The order in which the numbers of a block are stored, and what the place of each says about how large it will be.</summary>
internal sealed class Av1Scan
{
    /// <summary>0 when the numbers gather in the corner, 1 when they do in the first column, 2 in the first row.</summary>
    public readonly int Direction;
    public readonly ushort[] Order;

    /// <summary>For each place in the block: the lower six bits lead to the probabilities of <see cref="Av1Tables.Base"/>, the upper two to those of <see cref="Av1Tables.More"/>.</summary>
    public readonly byte[] Context;

    public Av1Scan(int tx, int direction)
    {
        Direction = direction;
        var (logWide, logHigh) = (Math.Min(5, (int)Av1Tables.TxWide[tx]), Math.Min(5, (int)Av1Tables.TxHigh[tx]));
        var (wide, high, taller) = (1 << logWide, 1 << logHigh, Av1Tables.TxHigh[tx] - Av1Tables.TxWide[tx]);
        Order = new ushort[wide * high];
        Context = new byte[wide * high];
        var at = 0;
        for (var sum = 0; direction == 0 && sum < wide + high - 1; sum++)
        {
            // Along the slanted lines: down in tall blocks, up in wide ones, and both in turns in squares.
            var down = wide < high || wide == high && (sum & 1) == 1;
            for (var i = 0; i <= sum; i++)
            {
                var (x, y) = down ? (sum - i, i) : (i, sum - i);
                if (x < wide && y < high) Order[at++] = (ushort)(y * wide + x);
            }
        }
        for (var i = 0; direction != 0 && i < Order.Length; i++) Order[i] = (ushort)(direction == 2 ? i : (i & high - 1) * wide + (i >> logHigh));
        for (var y = 0; y < high; y++)
            for (var x = 0; x < wide; x++)
            {
                var along = direction == 1 ? x : y;
                var (first, more) = direction != 0 ? (26 + 5 * Math.Min(along, 2), along == 0 ? 1 : 2)
                    : (taller > 0 && y < 2 ? 11 : taller < 0 && x < 2 ? 16 : x + y < 2 ? 1 : x + y < 4 ? 6 : 21, x < 2 && y < 2 ? 1 : 2);
                Context[y * wide + x] = (byte)(first | more << 6);
            }
        if (direction == 0) Context[0] = 0;
        Context[0] &= 63;
    }
}
