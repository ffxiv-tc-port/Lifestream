using FFXIVClientStructs.FFXIV.Client.UI;
using System;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Lifestream.CSExtensions;
public static unsafe class AddonAreaMapExtensions
{
    // ref 接收者：傳值的話讀的是整個窗（約 2 KB）的堆疊複本，CS 宣告的大小縮到位移以下就會讀到別的資料。
    extension(ref AddonAreaMap addon)
    {
        private short* HoveredCoordsPtr => (short*)((nint)Unsafe.AsPointer(ref addon) + 1968);
        private float HoveredX => (float)addon.HoveredCoordsPtr[0] + (float)addon.HoveredCoordsPtr[1] / 10f;
        private float HoveredY => (float)addon.HoveredCoordsPtr[2] + (float)addon.HoveredCoordsPtr[3] / 10f;
        public Vector2 HoveredCoords => new(addon.HoveredX, addon.HoveredY);
    }
}
