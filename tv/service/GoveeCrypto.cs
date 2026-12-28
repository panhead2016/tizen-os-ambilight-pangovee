using System;
using System.Security.Cryptography;

namespace Service
{
    // The encrypted Govee BLE session — govee-ble-local's "aes_rc4_psk", the
    // session the Govee Home app runs and the one Dalton's H6098 demands: the
    // lamp selects it from its BLE advertisement (encrypted=True,
    // pact_type=2, pact_code=1), NOT from the …2b12 characteristic, which is
    // absent on this lamp. Plaintext centrals are silently ignored and
    // dropped after ~9 s; this session was proven on the real lamp from a
    // Mac on 2026-12-28 (see GOVEE_NOTES.md, "v1.7.0 encrypted session").
    //
    // Ported from govee-ble-local (Brady-Woods), itself a port of the app's
    // com.govee.encryp.ble.Safe / Controller4Aes:
    //
    //   * Frame cipher (crypto.py): AES-ECB (no padding) over each whole
    //     16-byte block, then RC4 over the trailing remainder — for a 20-byte
    //     frame, AES-ECB on bytes 0..15 and RC4 on bytes 16..19. The RC4
    //     keystream restarts from the key schedule on every frame.
    //   * Handshake (transport/handshake.py): two e7 exchanges under a
    //     public pre-shared key. Step 1 (e7 01 + 17 random bytes) is answered
    //     with an e7 01 reply carrying the device-chosen 16-byte session key
    //     at bytes 2..17; step 2 (e7 02) is the confirm the lamp acks. The
    //     random fill is ignored by the device; the session key is entirely
    //     device-chosen.
    //   * Every frame after the handshake is encrypted with the session key,
    //     and every notification (command acks, the heartbeat echo) decrypts
    //     with it.
    //
    // ha-govee-led-ble's protocol/encryption_v1.py is the same scheme with
    // the same PSK (its HANDSHAKE_KEY is identical), which cross-checks the
    // constants here.
    //
    // No Tizen dependencies: this file is pure .NET so the test suite can
    // exercise it (vectors generated from the Python reference — see
    // GoveeCryptoTests).
    static class GoveeCrypto
    {
        // The app's pre-shared handshake key: the 16 ASCII bytes
        // "MakingLifeSmarte" (govee-ble-local const.py, PSK).
        public static readonly byte[] Psk =
        {
            (byte)'M', (byte)'a', (byte)'k', (byte)'i', (byte)'n', (byte)'g',
            (byte)'L', (byte)'i', (byte)'f', (byte)'e', (byte)'S', (byte)'m',
            (byte)'a', (byte)'r', (byte)'t', (byte)'e',
        };

        public const byte HandshakeOpcode = 0xE7;
        public const int StepRequestSessionKey = 1;   // e7 01
        public const int StepConfirm = 2;             // e7 02
        public const int FrameLength = 20;
        public const int SessionKeyLength = 16;
        private const int BlockLength = 16;
        private const int HandshakeFillLength = FrameLength - 3;   // opcode, step, checksum

        // One AES-ECB block, no padding (crypto.py's aes_ecb_block).
        public static byte[] AesEcbBlock(byte[] key16, byte[] block16, bool encrypt)
        {
            if (key16 == null || key16.Length != BlockLength)
                throw new ArgumentException("AES key must be exactly 16 bytes", nameof(key16));
            if (block16 == null || block16.Length != BlockLength)
                throw new ArgumentException("AES block must be exactly 16 bytes", nameof(block16));
            using (var aes = Aes.Create())
            {
                aes.Key = key16;
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                using (var transform = encrypt ? aes.CreateEncryptor() : aes.CreateDecryptor())
                    return transform.TransformFinalBlock(block16, 0, BlockLength);
            }
        }

        // Standard RC4 with a fresh key schedule per call, exactly the
        // reference's _rc4 (KSA in _rc4_ksa, PRGA in _rc4_prga). .NET has no
        // RC4, so it is implemented here.
        public static byte[] Rc4(byte[] key, byte[] data) => Rc4Apply(Rc4Schedule(key), data);

        private static int[] Rc4Schedule(byte[] key)
        {
            if (key == null || key.Length == 0)
                throw new ArgumentException("RC4 key must not be empty", nameof(key));
            var s = new int[256];
            for (int i = 0; i < 256; i++) s[i] = i;
            int j = 0;
            for (int i = 0; i < 256; i++)
            {
                j = (j + s[i] + key[i % key.Length]) & 0xFF;
                (s[i], s[j]) = (s[j], s[i]);
            }
            return s;
        }

        private static byte[] Rc4Apply(int[] schedule, byte[] data)
        {
            var s = (int[])schedule.Clone();
            var output = new byte[data.Length];
            int i = 0, j = 0;
            for (int k = 0; k < data.Length; k++)
            {
                i = (i + 1) & 0xFF;
                j = (j + s[i]) & 0xFF;
                (s[i], s[j]) = (s[j], s[i]);
                output[k] = (byte)(data[k] ^ s[(s[i] + s[j]) & 0xFF]);
            }
            return output;
        }

        // The frame transform (crypto.py's _transform): AES-ECB over the
        // whole 16-byte blocks, RC4 over the remainder, same length out.
        private static byte[] Transform(byte[] data, Func<byte[], byte[]> aesBlock, Func<byte[], byte[]> rc4)
        {
            var output = new byte[data.Length];
            int blocks = data.Length / BlockLength;
            for (int b = 0; b < blocks; b++)
            {
                var block = new byte[BlockLength];
                Array.Copy(data, b * BlockLength, block, 0, BlockLength);
                Array.Copy(aesBlock(block), 0, output, b * BlockLength, BlockLength);
            }
            int remainder = data.Length - blocks * BlockLength;
            if (remainder > 0)
            {
                var tail = new byte[remainder];
                Array.Copy(data, blocks * BlockLength, tail, 0, remainder);
                Array.Copy(rc4(tail), 0, output, blocks * BlockLength, remainder);
            }
            return output;
        }

        public static byte[] Encrypt(byte[] data, byte[] key16) =>
            Transform(data, block => AesEcbBlock(key16, block, true), tail => Rc4(key16, tail));

        public static byte[] Decrypt(byte[] data, byte[] key16) =>
            Transform(data, block => AesEcbBlock(key16, block, false), tail => Rc4(key16, tail));

        // The transform bound to one session key, with the RC4 key schedule
        // computed once (crypto.py's FrameCipher; the keystream still
        // restarts per frame, as Safe.g restarts it per call). One per
        // session, dropped with the key.
        public sealed class FrameCipher
        {
            private readonly byte[] _key;
            private readonly int[] _rc4Schedule;

            public FrameCipher(byte[] key16)
            {
                if (key16 == null || key16.Length != SessionKeyLength)
                    throw new ArgumentException("session key must be exactly 16 bytes", nameof(key16));
                _key = (byte[])key16.Clone();
                _rc4Schedule = Rc4Schedule(key16);
            }

            public byte[] Encrypt(byte[] data) =>
                Transform(data, block => AesEcbBlock(_key, block, true), tail => Rc4Apply(_rc4Schedule, tail));

            public byte[] Decrypt(byte[] data) =>
                Transform(data, block => AesEcbBlock(_key, block, false), tail => Rc4Apply(_rc4Schedule, tail));
        }

        // A plaintext handshake frame: [0xE7, step, 17 fill bytes, XOR
        // checksum]. The app fills the data field with random bytes the
        // device ignores (Controller4Aes.a); the fill is a parameter so
        // tests can build deterministic frames.
        public static byte[] BuildHandshakePlain(int step, byte[] fill)
        {
            if (fill == null || fill.Length != HandshakeFillLength)
                throw new ArgumentException($"handshake fill must be exactly {HandshakeFillLength} bytes", nameof(fill));
            var frame = new byte[FrameLength];
            frame[0] = HandshakeOpcode;
            frame[1] = (byte)step;
            Array.Copy(fill, 0, frame, 2, HandshakeFillLength);
            frame[FrameLength - 1] = Checksum(frame);
            return frame;
        }

        // A handshake request ready for the wire: a random-filled plaintext
        // frame encrypted under the PSK (handshake.py's build_step1 /
        // build_step2).
        public static byte[] BuildHandshakeRequest(int step)
        {
            var fill = new byte[HandshakeFillLength];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(fill);
            return Encrypt(BuildHandshakePlain(step, fill), Psk);
        }

        // Extracts the session key from a step-1 reply: decrypt under the
        // PSK and, if the frame is an e7 01, take bytes 2..17
        // (handshake.py's parse_session_key). Like the app, only the opcode
        // and step are checked — never the checksum. Null when the frame is
        // not a step-1 reply.
        public static byte[] ParseSessionKey(byte[] replyCiphertext)
        {
            if (replyCiphertext == null || replyCiphertext.Length != FrameLength) return null;
            var plain = Decrypt(replyCiphertext, Psk);
            if (plain[0] != HandshakeOpcode || plain[1] != StepRequestSessionKey) return null;
            var key = new byte[SessionKeyLength];
            Array.Copy(plain, 2, key, 0, SessionKeyLength);
            return key;
        }

        // True when the frame decrypts (under the PSK) to an e7 02 confirm
        // ack (handshake.py's is_step2_ack).
        public static bool IsConfirmAck(byte[] replyCiphertext)
        {
            if (replyCiphertext == null || replyCiphertext.Length != FrameLength) return false;
            var plain = Decrypt(replyCiphertext, Psk);
            return plain[0] == HandshakeOpcode && plain[1] == StepConfirm;
        }

        private static byte Checksum(byte[] frame)
        {
            byte checksum = 0;
            for (int i = 0; i < FrameLength - 1; i++) checksum ^= frame[i];
            return checksum;
        }
    }
}
