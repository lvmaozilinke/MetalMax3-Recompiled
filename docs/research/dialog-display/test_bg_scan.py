"""纯合成数据，检查同一字节内两像素的取舍、时间版本和窗口裁切。"""
import io
import struct
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from bg_scan import BANKS, SIZE, inspect


class ScanTest(unittest.TestCase):
    def sample(self, mask=15, prior=0, expected=0x21, visible=True, historical=False):
        data = bytearray(struct.pack('<5Ii', 0x33474244, 70, 660, 1, 0x06001600, -1))
        for value in (expected, mask, prior):
            buf = bytearray(SIZE)
            buf[0x4800] = value
            data.extend(buf)
        for y in range(192):
            line = bytearray(280)
            struct.pack_into('<I', line, 0, 0x12400)
            struct.pack_into('<H', line, 12, 0x101)
            struct.pack_into('<H', line, 64, 255)
            line[72] = 4
            line[128] = int(visible and y == 144)
            line[264:273] = BANKS
            data.extend(line)
        data.extend(bytes(192))
        layout = list(range(660))
        if historical:
            layout[0x95C00//1024] = 660
        data.extend(struct.pack('<660H', *layout))
        copies = bytearray(661*1024)
        struct.pack_into('<H', copies, 0x90800+18*64, 0x2F0)
        copies[0x95E00] = 0x21
        data.extend(copies)
        with tempfile.TemporaryDirectory() as tmp, redirect_stdout(io.StringIO()):
            path = Path(tmp)/'frame.bin'
            path.write_bytes(data)
            return inspect(path)

    def test_mixed(self):
        c = self.sample()
        self.assertEqual((c[2,'all'], c[2,'text']), (2, 1))
        self.assertEqual(self.sample(mask=0)[2,'text'], 0)
        self.assertEqual(self.sample(mask=255)[2,'text'], 2)

    def test_reject(self):
        self.assertEqual(self.sample(prior=3)[2,'under'], 1)
        self.assertEqual(self.sample(expected=0x23)[2,'stale'], 1)
        self.assertEqual(self.sample(visible=False)[2,'clipped'], 2)
        self.assertEqual(self.sample(historical=True)[2,'all'], 0)


if __name__ == '__main__':
    unittest.main()
