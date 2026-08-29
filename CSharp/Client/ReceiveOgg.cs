using Barotrauma;
//using Barotrauma.Items;
//using Barotrauma.Items.Components;
//using Barotrauma.Sounds;
using Barotrauma.Networking;
using System;
using System.Collections.Generic;
using System.IO;
//using System.Threading;
//using Microsoft.Xna.Framework;

namespace AI_NPCs
{
    static class ReceiveOgg
    {
        class Accum
        {
            public System.IO.MemoryStream Ms = new System.IO.MemoryStream(64 * 1024);
            public int Expected;
            public int Got;
            public bool Radio;
        }

        class AutonomousAccum : Accum
        {
            public ushort CharacterId;
            public int SessionToken;
            public int JobToken;
        }

        static readonly Dictionary<ushort, Accum> acc = new();
        static readonly Dictionary<int, AutonomousAccum> autonomousAcc = new();
        const int MAX_OGG_BYTES = 64 * 1024 * 1024;

        // Keep these in sync with the server sender
        const byte KIND_START = 0x01;
        const byte KIND_DATA  = 0x02;
        const byte KIND_END   = 0x03;

        public static void Handle(IReadMessage inc, bool debug)
        {
            byte kind = inc.ReadByte();

            if (kind == KIND_START)
            {
                ushort id = inc.ReadUInt16();
                int total = inc.ReadInt32();
                bool radio = inc.ReadByte() != 0;
                acc[id] = new Accum { Expected = total, Radio = radio };
                Utils.LogMessage($"[BOT-TTS][CL] START id={id} total={total}");
            }
            else if (kind == KIND_DATA)
            {
                ushort id = inc.ReadUInt16();
                int seq = inc.ReadInt32();
                int n = inc.ReadInt32();
                byte[] chunk = inc.ReadBytes(n);

                if (!acc.TryGetValue(id, out var a))
                    acc[id] = a = new Accum();

                a.Ms.Write(chunk, 0, chunk.Length);
                a.Got += n;
            }
            else if (kind == KIND_END)
            {
                ushort id = inc.ReadUInt16();
                if (!acc.TryGetValue(id, out var a)) return;

                // Write the .ogg to a temp file.
                string dir = System.IO.Path.Combine(Plugin.ModDir, "ServerSpeech");
                System.IO.Directory.CreateDirectory(dir);
                string path = System.IO.Path.Combine(dir, $"{id}-{System.DateTime.UtcNow.Ticks}.ogg");
                System.IO.File.WriteAllBytes(path, a.Ms.ToArray());

                a.Ms.Dispose();
                acc.Remove(id);

                // Find the character it is meant for.
                if (Entity.FindEntityByID(id) is Character ch)
                {
                    // Play it on that character.
                    TTSHelper.PlayOggSpeech(ch, path, a.Radio, debug, true);
                }

                Utils.LogMessage($"[BOT-TTS][CL] END id={id} wrote={path}");
            }
        }

        // Dedicated framing keeps cancellable autonomous audio compatible with
        // the legacy TTS and sound-effect message formats above.
        public static void HandleAutonomous(
            IReadMessage inc,
            bool debug,
            Action<int, int, int> onPlaybackStarted)
        {
            byte kind = inc.ReadByte();
            if (kind == KIND_START)
            {
                ushort characterId = inc.ReadUInt16();
                int jobToken = inc.ReadInt32();
                int total = inc.ReadInt32();
                bool radio = inc.ReadByte() != 0;
                int sessionToken = inc.ReadInt32();
                if (jobToken <= 0 || sessionToken <= 0 || total <= 0 || total > MAX_OGG_BYTES)
                {
                    return;
                }
                if (autonomousAcc.TryGetValue(jobToken, out var previous))
                {
                    previous.Ms.Dispose();
                }
                autonomousAcc[jobToken] = new AutonomousAccum
                {
                    CharacterId = characterId,
                    JobToken = jobToken,
                    SessionToken = sessionToken,
                    Expected = total,
                    Radio = radio
                };
                Utils.LogMessage($"[BOT-TTS][CL][Banter] START job={jobToken} session={sessionToken} total={total}", debug);
            }
            else if (kind == KIND_DATA)
            {
                int jobToken = inc.ReadInt32();
                int seq = inc.ReadInt32();
                int n = inc.ReadInt32();
                if (!autonomousAcc.TryGetValue(jobToken, out var a) ||
                    n <= 0 || n > 900 || a.Got + n > a.Expected)
                {
                    return;
                }
                byte[] chunk = inc.ReadBytes(n);
                a.Ms.Write(chunk, 0, chunk.Length);
                a.Got += chunk.Length;
            }
            else if (kind == KIND_END)
            {
                int jobToken = inc.ReadInt32();
                if (!autonomousAcc.TryGetValue(jobToken, out var a)) { return; }
                autonomousAcc.Remove(jobToken);

                if (a.Got != a.Expected)
                {
                    a.Ms.Dispose();
                    Utils.LogError($"[BOT-TTS][CL][Banter] Incomplete OGG job={jobToken}: {a.Got}/{a.Expected} bytes.");
                    return;
                }

                string dir = Path.Combine(Plugin.ModDir, "ServerSpeech");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"banter-{jobToken}-{DateTime.UtcNow.Ticks}.ogg");
                File.WriteAllBytes(path, a.Ms.ToArray());
                a.Ms.Dispose();

                if (Entity.FindEntityByID(a.CharacterId) is Character character)
                {
                    TTSHelper.QueueAutonomousOggSpeech(character, path, a.Radio, debug,
                        a.SessionToken, a.JobToken,
                        (started, durationMilliseconds) =>
                        {
                            if (started && durationMilliseconds > 0)
                            {
                                onPlaybackStarted?.Invoke(a.SessionToken, a.JobToken,
                                    durationMilliseconds);
                            }
                        });
                }
                else
                {
                    try { File.Delete(path); } catch { }
                }
                Utils.LogMessage($"[BOT-TTS][CL][Banter] END job={jobToken} wrote={path}", debug);
            }
        }

        public static void HandleAutonomousCancel(IReadMessage inc, bool debug)
        {
            int sessionToken = inc.ReadInt32();
            var discard = new List<int>();
            foreach (var pair in autonomousAcc)
            {
                if (pair.Value.SessionToken == sessionToken) { discard.Add(pair.Key); }
            }
            foreach (int jobToken in discard)
            {
                autonomousAcc[jobToken].Ms.Dispose();
                autonomousAcc.Remove(jobToken);
            }
            TTSHelper.CancelAutonomousSpeech(sessionToken);
            Utils.LogMessage($"[BOT-TTS][CL][Banter] CANCEL session={sessionToken}", debug);
        }
    }
}
