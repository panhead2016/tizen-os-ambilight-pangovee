using System;

namespace Service
{
    // The Govee BLE control protocol as implemented by teh-hippo/ha-govee-led-ble
    // (reference revision 955ea5862226a488132e6df7c01a1282c1d14bac).
    //
    // Every command is a fixed 20-byte frame whose last byte is the XOR of bytes
    // 0..18 (protocol/transport.py:11-17 and protocol/blocks/framing.ksy:5-12).
    // The H6099 package in that project uses these same service/characteristic
    // UUIDs through runtime/link.py:134-140. H6098 is not listed by the reference
    // project; see GOVEE_NOTES.md before treating any H6099 parameter as proven
    // for Dalton's H6098.
    static class GoveeProtocol
    {
        public const string ServiceUuid = "00010203-0405-0607-0809-0a0b0c0d1910";
        public const string WriteUuid = "00010203-0405-0607-0809-0a0b0c0d2b11";
        public const string ReadUuid = "00010203-0405-0607-0809-0a0b0c0d2b10";
        public const string EncryptionUuid = "00010203-0405-0607-0809-0a0b0c0d2b12";

        public const int FrameSize = 20;
        public const int MaxSegmentsInColourMask = 56;   // seven mask bytes in a static-colour frame

        // protocol/blocks/standard_commands.ksy:40-42 (power/brightness/multi opcodes)
        // and :67-82, :136-172 (multi/static/colour layout and segment mask).
        public static byte[] Power(bool on)
        {
            var frame = new byte[FrameSize];
            frame[0] = 0x33;
            frame[1] = 0x01;
            frame[2] = on ? (byte)1 : (byte)0;
            return Finish(frame);
        }

        public static byte[] Brightness(int percent)
        {
            if (percent < 0 || percent > 100) throw new ArgumentOutOfRangeException(nameof(percent));
            var frame = new byte[FrameSize];
            frame[0] = 0x33;
            frame[1] = 0x04;
            frame[2] = (byte)percent;
            return Finish(frame);
        }

        // A static RGB colour for the segments selected by mask. The mask is
        // least-significant-bit first: segment n (1-based) is bit n-1, serialised
        // little-endian (protocol/converters.py:139-148). Kelvin is zero for an
        // RGB colour, and the preview colour is zero, matching the reference
        // runtime's plain-colour path (runtime/intents/controls.py:63-64 and
        // :110-115).
        public static byte[] StaticColour(byte r, byte g, byte b, ulong segmentMask)
        {
            var frame = new byte[FrameSize];
            frame[0] = 0x33;   // command prefix
            frame[1] = 0x05;   // multi
            frame[2] = 0x15;   // multi sub-command: static
            frame[3] = 0x01;   // static sub-command: colour
            frame[4] = r;
            frame[5] = g;
            frame[6] = b;
            frame[7] = 0;      // Kelvin, big-endian u16; 0 = RGB colour
            frame[8] = 0;
            // Bytes 9..11 are the preview colour; the reference sends zeroes for
            // a direct RGB colour.
            for (int i = 0; i < 7; i++)
                frame[12 + i] = (byte)(segmentMask >> (8 * i));
            return Finish(frame);
        }

        public static ulong AllSegmentsMask(int segmentCount)
        {
            if (segmentCount < 1 || segmentCount > MaxSegmentsInColourMask)
                throw new ArgumentOutOfRangeException(nameof(segmentCount));
            return segmentCount == 64 ? ulong.MaxValue : (1UL << segmentCount) - 1UL;
        }

        private static byte[] Finish(byte[] frame)
        {
            byte checksum = 0;
            for (int i = 0; i < FrameSize - 1; i++) checksum ^= frame[i];
            frame[FrameSize - 1] = checksum;
            return frame;
        }
    }
}
