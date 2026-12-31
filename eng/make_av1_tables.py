"""Makes src/Kadr/Codecs/Av1.bin, the large tables a reader of AV1 pictures starts with: default probabilities, quantizer matrices and film grain.

    git clone https://github.com/AOMediaCodec/av1-spec
    python eng/make_av1_tables.py av1-spec src/Kadr/Codecs/Av1.bin

The numbers are read from the text of the specification (10.additional.tables.md). The small tables are written out in the code. The order here has to
be the one in Av1Tables.cs. Everything is packed with deflate:

    matrices       15 levels x (luma, chroma) x (the lower half of 32x32, then 32x16), each number as the difference from the one before it in the row
    grain          2048 numbers divided by 4, all low bytes, then all high bytes
    probabilities  32768 - each, without the last (always 0) and without the counter, all low bytes, then all high bytes
"""
import math
import re
import sys
import zlib

# Some are there twice, for the two directions of a vector, and Delta_Lf for each filter.
MODES = """Intrabc Intra_Frame_Y_Mode Uv_Mode_Cfl_Not_Allowed Uv_Mode_Cfl_Allowed Angle_Delta Partition_W8 Partition_W16 Partition_W32 Partition_W64
Partition_W128 Tx_8x8 Tx_16x16 Tx_32x32 Tx_64x64 Txfm_Split Filter_Intra_Mode Filter_Intra Segment_Id Skip Mv_Joint Mv_Class Mv_Sign Mv_Sign Mv_Bit Mv_Bit Mv_Class0_Bit Mv_Class0_Bit
Palette_Y_Size Palette_Uv_Size Palette_Size_2_Y_Color Palette_Size_3_Y_Color Palette_Size_4_Y_Color Palette_Size_5_Y_Color Palette_Size_6_Y_Color
Palette_Size_7_Y_Color Palette_Size_8_Y_Color Palette_Size_2_Uv_Color Palette_Size_3_Uv_Color Palette_Size_4_Uv_Color Palette_Size_5_Uv_Color
Palette_Size_6_Uv_Color Palette_Size_7_Uv_Color Palette_Size_8_Uv_Color Palette_Y_Mode Palette_Uv_Mode Delta_Q Delta_Lf Delta_Lf Delta_Lf Delta_Lf Delta_Lf
Intra_Tx_Type_Set1 Intra_Tx_Type_Set2 Inter_Tx_Type_Set1 Inter_Tx_Type_Set2 Inter_Tx_Type_Set3 Cfl_Sign Cfl_Alpha Use_Wiener Use_Sgrproj Restoration_Type""".split()

# These have one set for each of four ranges of the quantizer.
COEFFICIENTS = """Txb_Skip Eob_Pt_16 Eob_Pt_32 Eob_Pt_64 Eob_Pt_128 Eob_Pt_256 Eob_Pt_512 Eob_Pt_1024 Eob_Extra Dc_Sign Coeff_Base_Eob Coeff_Base
Coeff_Br""".split()


def table(text, name):
    """The nested list that the specification writes in curly braces after `name[ ... ] =`."""
    start = text.index("{", re.search(r"^ *" + name + r"\s*(\[.*\])+\s*=", text, re.M).end())
    depth, end = 0, start
    while True:
        depth += {"{": 1, "}": -1}.get(text[end], 0)
        end += 1
        if depth == 0:
            break
    body = re.sub(r"/\*.*?\*/|//.*", "", text[start:end], flags=re.S if "/*" in text[start:end] else 0)
    root, stack = [], []
    for token in re.findall(r"[{}]|-?\d+(?: *\* *\d+)?", body):
        if token == "{":
            stack.append([] if stack else root)
            if len(stack) > 1:
                stack[-2].append(stack[-1])
        elif token == "}":
            stack.pop()
        else:
            stack[-1].append(math.prod(int(n) for n in token.split("*")))
    return root


def rows(x):
    """The innermost lists, in order."""
    return [row for part in x for row in rows(part)] if isinstance(x[0], list) else [x]


def differences(row):
    return bytes((b - a) & 255 for a, b in zip([0] + row, row))


def halves(numbers):
    return bytes(n & 255 for n in numbers) + bytes(n >> 8 & 255 for n in numbers)


def main(spec, out):
    text = open(spec + "/10.additional.tables.md", encoding="utf-8").read()
    data = b""
    for level in table(text, "Quantizer_Matrix"):
        for m in level:
            square, wide = m[336:1360], m[2192:2704]
            assert all(square[y * 32 + x] == square[x * 32 + y] for y in range(32) for x in range(32))
            assert all(m[1680 + y * 16 + x] == wide[x * 32 + y] for y in range(32) for x in range(16))
            data += b"".join(differences(square[y * 32:y * 33 + 1]) for y in range(32))
            data += b"".join(differences(wide[y * 32:y * 32 + 32]) for y in range(16))
    data += halves([n // 4 for n in table(text, "Gaussian_Sequence")])
    numbers = []
    for q in range(5):
        for name in MODES if q == 0 else COEFFICIENTS:
            t = table(text, "Default_" + name + "_Cdf")
            r = rows(t if q == 0 else t[q - 1])
            assert all(row[-2:] == [32768, 0] and len(row) == len(r[0]) for row in r), name
            if q < 2:
                print(name, len(r), len(r[0]) - 1)
            numbers += [32768 - n for row in r for n in row[:-2]]
    data += halves(numbers)
    packer = zlib.compressobj(9, zlib.DEFLATED, -15, 9)
    packed = packer.compress(data) + packer.flush()
    open(out, "wb").write(packed)
    print(len(data), "->", len(packed))


main(*sys.argv[1:])
