// Tests for the encrypted Govee session (GoveeCrypto) and its config gate.
//
// The expected bytes were generated from the Python reference implementation
// (govee-ble-local, Brady-Woods) on 2026-12-28 — the same library that
// controlled Dalton's H6098 from a Mac that night — not invented here:
//   * the AES block vector is the FIPS-197 example and the RC4 vector the
//     classic "Key"/"Plaintext" one; the Python library reproduces both, and
//     these tests pin the C# port to the same outputs;
//   * the frame vectors are govee_ble_local.crypto.encrypt/decrypt of the
//     listed plaintexts under the PSK and under a fixed session key;
//   * the handshake vectors are transport/handshake.py's build_step1 /
//     build_step2 with the random fill pinned (a0..b0), and device replies
//     built the same way around a known session key;
//   * the frames-log pairs are copied from the real hardware session
//     (evidence/govee-frames.log): they pin the property the log proves —
//     within one session the RC4 tail keystream (wire XOR plain, bytes
//     16..19) is identical for every frame, because the keystream restarts
//     per frame; across sessions it differs, because the key is per-session.
//     The session keys themselves never appear in the log (the library
//     redacts handshake frames), so the log cannot pin full frame bytes.
using System;

namespace Service
{
    static partial class Program
    {
        private static byte[] HexBytes(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(2 * i, 2), 16);
            return bytes;
        }

        private static string HexOf(byte[] bytes) =>
            bytes == null ? "<null>" : BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static void GoveeCryptoTests()
        {
            // ---- the primitives, against their published vectors
            Check(BytesEqual(
                GoveeCrypto.AesEcbBlock(HexBytes("000102030405060708090a0b0c0d0e0f"), HexBytes("00112233445566778899aabbccddeeff"), true),
                HexBytes("69c4e0d86a7b0430d8cdb78070b4c55a")), "govee crypto: AES-ECB encrypt matches the FIPS-197 vector");
            Check(BytesEqual(
                GoveeCrypto.AesEcbBlock(HexBytes("000102030405060708090a0b0c0d0e0f"), HexBytes("69c4e0d86a7b0430d8cdb78070b4c55a"), false),
                HexBytes("00112233445566778899aabbccddeeff")), "govee crypto: AES-ECB decrypt inverts it");
            Check(BytesEqual(
                GoveeCrypto.Rc4(HexBytes("4b6579"), HexBytes("506c61696e74657874")),
                HexBytes("bbf316e8d940af0ad3")), "govee crypto: RC4 matches the classic Key/Plaintext vector");

            // ---- the PSK is the app's public key, byte for byte
            Check(HexOf(GoveeCrypto.Psk) == "4d616b696e674c696665536d61727465",
                "govee crypto: PSK is the ASCII \"MakingLifeSmarte\"");

            // ---- frame transforms under the PSK and a fixed session key
            var sessionKey = HexBytes("101112131415161718191a1b1c1d1e1f");
            var frames = new[]
            {
                ("power",      "3301010000000000000000000000000000000033", "7e23fe355df5017a39440e3574a16ab868ee406c", "d7c94bb5254c7e1aabf9db93f0e760634bb000ff"),
                ("brightness", "3304640000000000000000000000000000000053", "d8eef920343ffc55c0e649f8f769905868ee400c", "306c99a1d5414b8e1609b2b11d8eacc84bb0009f"),
                ("colour red", "33051501ff00000000000000ff3f00000000001d", "80a5033d39624c8409adf280d1afd38d68ee4042", "31799075c2b4f15dee965fd3f459b4084bb000d1"),
                ("heartbeat",  "aa000000000000000000000000000000000000aa", "996e9034e2138ad650bebd2c20b53ddc68ee40f5", "2e5a953298ef71f1228820499f0710334bb00066"),
                ("seq 20",     "000102030405060708090a0b0c0d0e0f10111213", "f7945081941d0ddf2d77cfdd8907904878ff524c", "9c54d571702cfa0f03f36215676bab785ba112df"),
                ("seq 16",     "000102030405060708090a0b0c0d0e0f",         "f7945081941d0ddf2d77cfdd89079048",         "9c54d571702cfa0f03f36215676bab78"),
                ("seq 17",     "000102030405060708090a0b0c0d0e0f10",       "f7945081941d0ddf2d77cfdd8907904878",       "9c54d571702cfa0f03f36215676bab785b"),
                ("seq 40",     "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2021222324252627",
                               "f7945081941d0ddf2d77cfdd89079048812caeb3fa31d9e0b3a74bf3090abead48cf627c25c8a8c6",
                               "9c54d571702cfa0f03f36215676bab78b7ad78216c5569d6da1aab87f6dbc5616b9122efd9253dd5"),
            };
            var cipher = new GoveeCrypto.FrameCipher(sessionKey);
            foreach (var (name, plainHex, pskWireHex, sessWireHex) in frames)
            {
                var plain = HexBytes(plainHex);
                Check(BytesEqual(GoveeCrypto.Encrypt(plain, GoveeCrypto.Psk), HexBytes(pskWireHex)),
                    $"govee crypto: {name} encrypts to the reference bytes under the PSK");
                Check(BytesEqual(GoveeCrypto.Decrypt(HexBytes(pskWireHex), GoveeCrypto.Psk), plain),
                    $"govee crypto: {name} decrypts back under the PSK");
                Check(BytesEqual(GoveeCrypto.Encrypt(plain, sessionKey), HexBytes(sessWireHex)),
                    $"govee crypto: {name} encrypts to the reference bytes under the session key");
                Check(BytesEqual(cipher.Encrypt(plain), HexBytes(sessWireHex)),
                    $"govee crypto: FrameCipher encrypts {name} identically");
                Check(BytesEqual(cipher.Decrypt(HexBytes(sessWireHex)), plain),
                    $"govee crypto: FrameCipher decrypts {name} back");
            }

            // ---- the heartbeat frame the H6098 profile names (code 0)
            Check(HexOf(GoveeProtocol.Heartbeat()) == "aa000000000000000000000000000000000000aa",
                "govee protocol: heartbeat is the aa 00 frame with its XOR checksum");

            // ---- handshake frames with the fill pinned (a0..b0)
            var fill = new byte[17];
            for (int i = 0; i < fill.Length; i++) fill[i] = (byte)(0xA0 + i);
            var step1Plain = GoveeCrypto.BuildHandshakePlain(GoveeCrypto.StepRequestSessionKey, fill);
            Check(HexOf(step1Plain) == "e701a0a1a2a3a4a5a6a7a8a9aaabacadaeafb056",
                "govee handshake: step-1 plaintext layout [e7 01 fill checksum]");
            Check(HexOf(GoveeCrypto.Encrypt(step1Plain, GoveeCrypto.Psk)) == "e56b87a7390695382adbb699533a64cbc641f009",
                "govee handshake: step-1 wire bytes match the reference build");
            var step2Plain = GoveeCrypto.BuildHandshakePlain(GoveeCrypto.StepConfirm, fill);
            Check(HexOf(step2Plain) == "e702a0a1a2a3a4a5a6a7a8a9aaabacadaeafb055",
                "govee handshake: step-2 plaintext layout [e7 02 fill checksum]");
            Check(HexOf(GoveeCrypto.Encrypt(step2Plain, GoveeCrypto.Psk)) == "467f830805d699814667affae9656aa2c641f00a",
                "govee handshake: step-2 wire bytes match the reference build");

            // ---- device replies: the session key comes out of an e7 01, the
            // confirm is recognised, and other frames are not mistaken for them
            var reply1Wire = HexBytes("2a66e4d3367c78e244591c6a1c9f3d1176f11ae3");
            Check(BytesEqual(GoveeCrypto.ParseSessionKey(reply1Wire), sessionKey),
                "govee handshake: ParseSessionKey extracts the key from an e7 01 reply");
            var ack2Wire = HexBytes("58d44c37dac08998f21ccd3cd2698a8c32b41ae0");
            Check(GoveeCrypto.IsConfirmAck(ack2Wire), "govee handshake: IsConfirmAck accepts an e7 02 reply");
            Check(GoveeCrypto.ParseSessionKey(ack2Wire) == null, "govee handshake: an e7 02 reply yields no session key");
            Check(!GoveeCrypto.IsConfirmAck(reply1Wire), "govee handshake: an e7 01 reply is not the confirm ack");
            Check(GoveeCrypto.ParseSessionKey(HexBytes("7e23fe355df5017a39440e3574a16ab868ee406c")) == null,
                "govee handshake: a PSK-encrypted power frame is not a session-key reply");
            Check(GoveeCrypto.ParseSessionKey(new byte[19]) == null && !GoveeCrypto.IsConfirmAck(new byte[21]),
                "govee handshake: wrong-length frames are rejected");

            // ---- the real hardware session (evidence/govee-frames.log,
            // 2026-12-28): within a session the RC4 tail keystream is one
            // constant; across sessions it differs.
            string TailKeystream(string plainHex, string wireHex)
            {
                var p = HexBytes(plainHex);
                var w = HexBytes(wireHex);
                var ks = new byte[4];
                for (int i = 0; i < 4; i++) ks[i] = (byte)(p[16 + i] ^ w[16 + i]);
                return HexOf(ks);
            }
            var s1a = TailKeystream("3301010000000000000000000000000000000033", "a16229dc070db7359730fb083e368753436fdf17");
            var s1b = TailKeystream("33051501ff00000000000000ff3f00000000001d", "22ce56772fb2c5e6cadfbf636cd0c6aa436fdf39");
            var s1c = TailKeystream("aa000000000000000000000000000000000000aa", "3004698a5cae04c142860ebcc1bb7501436fdf8e");
            var s1d = TailKeystream("3301000000000000000000000000000000000032", "0bd503ca9733fc7b09bcafe9121e9263436fdf16");
            Check(s1a == s1b && s1b == s1c && s1c == s1d,
                "govee frames log: session 1's tail keystream is constant across command, colour, heartbeat and ack frames");
            var s2a = TailKeystream("330515010000ff0000000000ff3f00000000001d", "ded4e51150060f7151f6380ce4aa1d82a8431cc9");
            var s2b = TailKeystream("aa000000000000000000000000000000000000aa", "bffbc52837ae49feb62f7cc69eb5a7dfa8431c7e");
            Check(s2a == s2b, "govee frames log: session 2's tail keystream is constant within the session");
            Check(s1a != s2a, "govee frames log: the two sessions use different keystreams (per-session keys)");

            // ---- the config gate
            var enc = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""encryption"": ""aes_rc4_psk"" } }");
            Check(enc.Govee.Enabled && enc.Govee.UseEncryption && enc.Govee.Encryption == GoveeSettings.EncryptionAesRc4Psk,
                "govee config: encryption aes_rc4_psk enables the encrypted session");
            var plainCfg = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true } }");
            Check(plainCfg.Govee.Enabled && !plainCfg.Govee.UseEncryption && plainCfg.Govee.Encryption == GoveeSettings.EncryptionNone,
                "govee config: no encryption key keeps the plaintext session");
            var noneCfg = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""encryption"": ""none"" } }");
            Check(noneCfg.Govee.Enabled && !noneCfg.Govee.UseEncryption,
                "govee config: encryption none keeps the plaintext session");
            var bogus = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""encryption"": ""rot13"" } }");
            Check(!bogus.Govee.Enabled && bogus.Warnings.Exists(w => w.Contains("govee.encryption")),
                "govee config: an unknown encryption value disables the output with a warning");
            Check(!enc.Govee.SameAs(plainCfg.Govee) && enc.Govee.Copy().Encryption == GoveeSettings.EncryptionAesRc4Psk,
                "govee config: SameAs and Copy carry the encryption setting");
        }
    }
}
