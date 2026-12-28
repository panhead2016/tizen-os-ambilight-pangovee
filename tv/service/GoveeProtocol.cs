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

        // Client Characteristic Configuration descriptor — writing {0x01, 0x00}
        // to it subscribes to notifications on the read characteristic.
        public const string CccdUuid = "00002902-0000-1000-8000-00805f9b34fb";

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

        // The keep-alive an encrypted (aes_rc4_psk) session sends every 2 s:
        // the H6098's profile in govee-ble-local (profile '203') names
        // heartbeat code 0, i.e. an 0xAA query frame with domain 0, and the
        // lamp echoes it (identical plaintext in the 2026-12-28 frames log).
        // The firmware drops a link with no write for ~10 s, so a held
        // session must never go quiet (govee-ble-local const.py,
        // HEARTBEAT_INTERVAL). Sent encrypted, like every post-handshake
        // frame.
        public static byte[] Heartbeat()
        {
            var frame = new byte[FrameSize];
            frame[0] = 0xAA;
            frame[1] = 0x00;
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

        // One message carrying the colours of four neighbouring segments
        // (33 05 15 04, page counted from 1). Taken from
        // theoryofchao/govee-tv-backlight-sync (MIT, made for the H2A41);
        // not yet confirmed on the H6098.
        public const int SegmentsPerPage = 4;

        public static byte[] PaintPage(byte[] rgb, int page)
        {
            var frame = new byte[FrameSize];
            frame[0] = 0x33;
            frame[1] = 0x05;
            frame[2] = 0x15;
            frame[3] = 0x04;
            frame[4] = (byte)(page + 1);
            int start = page * SegmentsPerPage * 3;
            int length = Math.Min(SegmentsPerPage * 3, rgb.Length - start);
            Array.Copy(rgb, start, frame, 5, length);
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

    // The session format a lamp declares through its encryption-marker
    // characteristic (…2b12), classified the way the reference's
    // parse_marker classifies it (protocol/encryption.py, against
    // protocol/blocks/encryption.ksy; vectors in
    // tests/protocol/test_encryption.py of the reference repo).
    enum GoveeMarkerSession
    {
        Plaintext,   // empty marker, unrecognised format, or version 0
        V1,
        V2,
        Invalid,     // a recognised format too short to hold its fields
    }

    readonly struct GoveeMarker
    {
        public GoveeMarkerSession Session { get; }
        public int Version { get; }    // raw version byte of a recognised marker; 0 otherwise
        public bool? Flag { get; }     // with_protocol_id markers only: version > plaintext

        public GoveeMarker(GoveeMarkerSession session, int version, bool? flag)
        {
            Session = session;
            Version = version;
            Flag = flag;
        }

        public string Label
        {
            get
            {
                switch (Session)
                {
                    case GoveeMarkerSession.V1: return "v1";
                    case GoveeMarkerSession.V2: return "v2";
                    case GoveeMarkerSession.Invalid: return "invalid";
                    default: return "plaintext-v0";
                }
            }
        }
    }

    static class GoveeMarkerParser
    {
        // Port of parse_marker (protocol/encryption.py). The marker is
        // [format][body…]: format 1 (version_only) is [1][version][tail…],
        // format 2 (with_protocol_id) is
        // [2][version][fast_connect][protocol_type u16be][protocol_code][tail…].
        // Any other format byte matches no case in the schema's switch, so the
        // body stays unparsed bytes and the marker declares plaintext — the
        // same outcome as an empty marker. A recognised format too short for
        // its fixed fields is refused (Invalid here; the reference raises
        // INVALID_MARKER). parse_marker returns the raw version byte for
        // versions it does not know; the session classification below only
        // distinguishes plaintext / v1 / v2, so an unknown version is reported
        // as plaintext with its raw value preserved in GoveeMarker.Version.
        public static GoveeMarker ParseMarker(byte[] data)
        {
            if (data == null || data.Length == 0)
                return new GoveeMarker(GoveeMarkerSession.Plaintext, 0, null);

            int format = data[0];
            if (format != 1 && format != 2)
                return new GoveeMarker(GoveeMarkerSession.Plaintext, 0, null);

            int version;
            bool? flag = null;
            if (format == 1)
            {
                if (data.Length < 2)
                    return new GoveeMarker(GoveeMarkerSession.Invalid, 0, null);
                version = data[1];
            }
            else
            {
                if (data.Length < 6)
                    return new GoveeMarker(GoveeMarkerSession.Invalid, 0, null);
                version = data[1];
                flag = version > 0;
            }

            var session = version == 1 ? GoveeMarkerSession.V1
                        : version == 2 ? GoveeMarkerSession.V2
                        : GoveeMarkerSession.Plaintext;
            return new GoveeMarker(session, version, flag);
        }
    }
}
