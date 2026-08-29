using System;
using System.IO;
using System.Linq;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using System.IO.Compression;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Barotrauma;
using Barotrauma.Particles;

namespace AI_NPCs
{
    /// <summary>
    /// Renders a room-only screenshot into an RT, draws nameplates, then (optionally) saves PNG to disk
    /// and always produces base64 for vision calls.
    ///
    /// Callback rules:
    /// - If you pass Action onDone: it ALWAYS runs on the main thread (success or failure).
    ///   Read LastOk/LastBase64/LastError inside that callback.
    /// </summary>
    public static class RoomOnlyScreenshot
    {
        // Last result for Lua to read after callback fires
        public static string LastBase64 = null;
        public static bool   LastOk     = false;
        public static string LastError  = null;

        // Output scaling (100 = original size, 90 = 90% size, etc.)
        public static int OutputScalePercent = 80;

        // Vision cost guardrails
        public static int MaxVisionWidth  = 2400;
        public static int MaxVisionHeight = 800;
        public static int MaxVisionPixels = 1200000; // ~1600*750

        // ---- toggles / options ----
        public static bool IncludeParticles  = true;
        public static bool ShowNameplates    = true;
        public static bool DebugLog          = false;
        public static bool DebugHeadDots     = false;

        // label look
        public static bool  UseLargeLabels       = true;   // true => GUIStyle.Font, false => GUIStyle.SmallFont
        public static float CharLabelOffsetPx    = 90f;    // screen pixels above feet
        public static bool  LabelImportantItems  = true;   // draw labels for tagged items
        public static float ItemLabelOffsetPx    = 48f;    // screen pixels above item anchor
        // "fabricator".ToIdentifier(), "deconstructor".ToIdentifier()
        public static Identifier[] ItemLabelTags = { "weapon".ToIdentifier() };

        // ---- cached entry points ----
        private static Action<Item, SpriteBatch>                    s_drawItemNoCam;
        private static Action<ParticleManager, SpriteBatch>         s_drawParticlesNoCam;
        private static Action<ParticleManager, SpriteBatch, Camera> s_drawParticlesCam;
        private static Action<Character, SpriteBatch, Camera>       s_drawCharacter;

        private static Texture2D _pixel;

        // explicit blends
        private static readonly BlendState s_nonPremultiplied = new BlendState
        {
            ColorSourceBlend      = Blend.SourceAlpha,
            ColorDestinationBlend = Blend.InverseSourceAlpha,
            AlphaSourceBlend      = Blend.SourceAlpha,
            AlphaDestinationBlend = Blend.InverseSourceAlpha
        };

        // ---------------- PUBLIC API ----------------

        // Lua-friendly overload: Action has no args; read Last* inside it
        public static bool SaveRoomSized(Character who, string filePath, int padPx, float roomScale, bool writePngToDisk, Action onDone)
            => SaveCore(who, filePath, overrideRtSize: null, padPx: padPx, roomScale: roomScale,
                        writePngToDisk: writePngToDisk, onDone: onDone);

        public static bool TryRenderToTexture(Character who, out RenderTarget2D rt, out int rtW, out int rtH, int padPx = 0, float roomScale = 1f)
        {
            float pct = OutputScalePercent / 100f;

            // clamp to something sane so you don't accidentally create 0x0 or massive images
            if (pct < 0.05f) pct = 0.05f;     // 5% minimum
            if (pct > 2.00f) pct = 2.00f;     // 200% maximum (optional)

            float effectiveRoomScale = roomScale * pct;

            rt = null; rtW = rtH = 0;

            if (who == null || who.Removed) { Utils.LogMessage("[RoomShot] No character.", DebugLog, Color.Orange); return false; }
            if (GameMain.Instance?.GraphicsDevice == null) { Utils.LogMessage("[RoomShot] GraphicsDevice not ready.", DebugLog, Color.Red); return false; }
            if (Submarine.MainSub == null) { Utils.LogMessage("[RoomShot] No MainSub.", DebugLog, Color.Red); return false; }
            if (GameMain.GameScreen?.Cam == null) { Utils.LogMessage("[RoomShot] No camera.", DebugLog, Color.Red); return false; }

            EnsureDelegates();

            var gd  = GameMain.Instance.GraphicsDevice;
            var cam = GameMain.GameScreen.Cam;
            var vp  = gd.Viewport;

            Utils.LogMessage($"[RoomShot] Enter TryRenderToTexture TID={System.Threading.Thread.CurrentThread.ManagedThreadId} vp=({vp.Width}x{vp.Height})",
                             DebugLog, Color.LightGreen);

            Hull hull = ResolveHull(who);
            if (hull == null) { Utils.LogMessage("[RoomShot] Couldn’t resolve a hull for the character.", DebugLog, Color.Orange); return false; }

            Rectangle hullWorld = GetHullWorldRectValidated(hull, who.WorldPosition);
            if (hullWorld.Width <= 0 || hullWorld.Height <= 0)
            { Utils.LogMessage($"[RoomShot] Bad hull rect: {hullWorld}", DebugLog, Color.Red); return false; }

            var hullClientClamped = ProjectHullToClient(hullWorld, cam, true, vp.Width, vp.Height);
            if (hullClientClamped.Width <= 0 || hullClientClamped.Height <= 0)
            {
                Utils.LogMessage($"[RoomShot] Skip: hull not in client view. hullWorld={hullWorld}", DebugLog, Color.Orange);
                return false;
            }

            var hullClient = ProjectHullToClient(hullWorld, cam, false, vp.Width, vp.Height);

            // Auto-size to room (+pad)
            rtW = Math.Max(1, (int)Math.Round((hullClient.Width  + padPx * 2) * effectiveRoomScale));
            rtH = Math.Max(1, (int)Math.Round((hullClient.Height + padPx * 2) * effectiveRoomScale));

            float scale = effectiveRoomScale;
            float destW = hullClient.Width  * scale;
            float destH = hullClient.Height * scale;

            int offX = (int)Math.Round((rtW - destW) * 0.5f);
            int offY = (int)Math.Round((rtH - destH) * 0.5f);

            var roomRectRT = new Rectangle(offX, offY, (int)Math.Round(destW), (int)Math.Round(destH));
            if (roomRectRT.Width <= 0 || roomRectRT.Height <= 0)
            {
                Utils.LogMessage($"[RoomShot] roomRectRT invalid: {roomRectRT} hullClient={hullClient} rt=({rtW}x{rtH})",
                                 DebugLog, Color.Red);
                return false;
            }

            Matrix A = Matrix.CreateTranslation(new Vector3(-hullClient.Left, -hullClient.Top, 0f))
                     * Matrix.CreateScale(new Vector3(scale, scale, 1f))
                     * Matrix.CreateTranslation(new Vector3(offX, offY, 0f));

            Matrix WorldToRT  = cam.Transform * A;
            Matrix ClientToRT = A;

            var labels = ShowNameplates ? BuildLabels(who, cam, hullWorld) : new List<LabelEntry>(0);

            var guiFont = UseLargeLabels ? (GUIStyle.Font ?? GUIStyle.SmallFont)
                                         : (GUIStyle.SmallFont ?? GUIStyle.Font);

            if (ShowNameplates)
            {
                Utils.LogMessage($"[RoomShot] Label font: {(guiFont == null ? "NULL" : guiFont.ToString())} (UseLarge={UseLargeLabels})",
                                 DebugLog, guiFont == null ? Color.Orange : Color.LightGreen);
            }

            var rasterScissor = new RasterizerState { ScissorTestEnable = true };

            rt = new RenderTarget2D(gd, rtW, rtH, false, SurfaceFormat.Color, DepthFormat.None);

            using var sb = new SpriteBatch(gd);

            var prevTargets = gd.GetRenderTargets();
            var prevVP      = gd.Viewport;
            var prevSc      = gd.ScissorRectangle;

            try
            {
                Utils.LogMessage($"[RoomShot] Binding main RT {rtW}x{rtH} ...", DebugLog, Color.LightGreen);

                gd.SetRenderTarget(rt);
                gd.Viewport = new Viewport(0, 0, rtW, rtH);
                gd.ScissorRectangle = roomRectRT;

                gd.Clear(new Color(8, 13, 19));

                // -------- PASS 1: BACK STRUCTURE --------
                sb.Begin(SpriteSortMode.BackToFront, s_nonPremultiplied,
                         SamplerState.PointClamp, DepthStencilState.None, rasterScissor, null, WorldToRT);
                Submarine.Draw(sb);
                sb.End();

                // -------- PASS 2: ITEMS (+ particles no-cam) --------
                int itemsDrawn = 0, itemErrors = 0;

                sb.Begin(SpriteSortMode.BackToFront, s_nonPremultiplied,
                         SamplerState.PointClamp, DepthStencilState.None, rasterScissor, null, WorldToRT);

                foreach (var it in Item.ItemList)
                {
                    if (it == null || it.Removed) continue;
                    if (!IsInHull(hullWorld, it.WorldPosition)) continue;

                    try
                    {
                        s_drawItemNoCam?.Invoke(it, sb);
                        itemsDrawn++;
                    }
                    catch (Exception ex)
                    {
                        itemErrors++;
                        if (itemErrors <= 3)
                            Utils.LogMessage($"[RoomShot] Item.Draw failed: {ex.GetType().Name} {ex.Message}", DebugLog, Color.Orange);
                    }
                }

                if (IncludeParticles && GameMain.ParticleManager != null)
                {
                    try { s_drawParticlesNoCam?.Invoke(GameMain.ParticleManager, sb); }
                    catch (Exception ex)
                    {
                        Utils.LogMessage($"[RoomShot] ParticleManager.Draw(noCam) failed: {ex.GetType().Name} {ex.Message}", DebugLog, Color.Orange);
                    }
                }

                sb.End();

                // -------- PASS 3: FRONT STRUCTURE --------
                sb.Begin(SpriteSortMode.BackToFront, s_nonPremultiplied,
                         SamplerState.PointClamp, DepthStencilState.None, rasterScissor, null, WorldToRT);
                Submarine.DrawFront(sb);
                Submarine.DrawDamageable(sb, null);
                sb.End();

                // -------- PASS 4: CHARACTERS --------
                int charsInHull = 0, charsDrawn = 0, charErrors = 0;

                sb.Begin(SpriteSortMode.BackToFront, s_nonPremultiplied,
                         SamplerState.PointClamp, DepthStencilState.None, rasterScissor, null, WorldToRT);

                foreach (var ch in Character.CharacterList)
                {
                    if (ch == null || ch.Removed) continue;
                    if (!IsInHull(hullWorld, ch.WorldPosition)) continue;

                    charsInHull++;

                    if (s_drawCharacter == null)
                    {
                        Utils.LogMessage("[RoomShot] s_drawCharacter is NULL (Character.Draw overload not resolved).", DebugLog, Color.Red);
                        break;
                    }

                    try
                    {
                        s_drawCharacter.Invoke(ch, sb, cam);
                        charsDrawn++;
                    }
                    catch (Exception ex)
                    {
                        charErrors++;
                        if (charErrors <= 3)
                            Utils.LogMessage($"[RoomShot] Character.Draw failed: {ex.GetType().Name} {ex.Message}", DebugLog, Color.Orange);
                    }
                }

                sb.End();

                // -------- PASS 5: PARTICLES WITH CAMERA (client space) --------
                if (IncludeParticles && GameMain.ParticleManager != null && s_drawParticlesCam != null)
                {
                    try
                    {
                        sb.Begin(SpriteSortMode.BackToFront, s_nonPremultiplied,
                                 SamplerState.PointClamp, DepthStencilState.None, rasterScissor, null, ClientToRT);
                        s_drawParticlesCam(GameMain.ParticleManager, sb, cam);
                        sb.End();
                    }
                    catch (Exception ex)
                    {
                        Utils.LogMessage($"[RoomShot] ParticleManager.Draw(cam) failed: {ex.GetType().Name} {ex.Message}", DebugLog, Color.Orange);
                    }
                }
                else if (IncludeParticles && GameMain.ParticleManager != null && s_drawParticlesCam == null)
                {
                    Utils.LogMessage("[RoomShot] ParticleManager.Draw(cam) not resolved (no overload found).", DebugLog, Color.Orange);
                }

                // -------- PASS 6: LABELS --------
                if (ShowNameplates && labels.Count > 0)
                {
                    if (guiFont == null)
                    {
                        Utils.LogMessage("[RoomShot] Labels: GUIStyle font is NULL; skipping labels.", DebugLog, Color.Orange);
                    }
                    else
                    {
                        var labelScissor = ComputeLabelScissorRT(labels, guiFont, ClientToRT, roomRectRT, rtW, rtH);
                        gd.ScissorRectangle = labelScissor;

                        EnsurePixel(sb.GraphicsDevice);

                        sb.Begin(SpriteSortMode.Immediate, s_nonPremultiplied,
                                 SamplerState.LinearClamp, DepthStencilState.None, rasterScissor, null, ClientToRT);

                        const int padX = 6;
                        const int padY = 2;
                        var bgColor = new Color(0, 0, 0, 220);

                        foreach (var e in labels)
                        {
                            Vector2 sz = guiFont.MeasureString(e.Text);
                            Vector2 drawTL = e.ClientPos - new Vector2(sz.X * 0.5f, sz.Y);

                            var bgRect = new Rectangle(
                                (int)Math.Floor(drawTL.X) - padX,
                                (int)Math.Floor(drawTL.Y) - padY,
                                (int)Math.Ceiling(sz.X) + padX * 2,
                                (int)Math.Ceiling(sz.Y) + padY * 2
                            );

                            sb.Draw(_pixel, bgRect, bgColor);
                            GUI.DrawString(sb, drawTL + new Vector2(1, 1), e.Text, new Color(0, 0, 0, 200), null, 0, guiFont);
                            GUI.DrawString(sb, drawTL,                    e.Text, Color.White,         null, 0, guiFont);
                        }

                        sb.End();

                        gd.ScissorRectangle = roomRectRT;
                    }
                }

                // -------- OPTIONAL: head dots --------
                if (DebugHeadDots)
                {
                    EnsurePixel(sb.GraphicsDevice);

                    sb.Begin(SpriteSortMode.Deferred, s_nonPremultiplied,
                             SamplerState.PointClamp, DepthStencilState.None, rasterScissor, null, ClientToRT);

                    foreach (var ch in Character.CharacterList)
                    {
                        if (ch == null || ch.Removed) continue;
                        if (!IsInHull(hullWorld, ch.WorldPosition)) continue;

                        var head = cam.WorldToScreen(ch.WorldPosition) - new Vector2(0f, CharLabelOffsetPx * GUI.Scale);
                        DrawDotClient(sb, head, Color.Gold);
                    }

                    sb.End();
                }

                Utils.LogMessage($"[RoomShot] RenderOK rt=({rtW}x{rtH}) hullClient={hullClient} roomRectRT={roomRectRT}",
                                 DebugLog, Color.Cyan);
                Utils.LogMessage($"[RoomShot] ItemsDrawn={itemsDrawn} ItemErr={itemErrors} CharsInHull={charsInHull} CharsDrawn={charsDrawn} CharErr={charErrors} Labels={labels.Count}",
                                 DebugLog, Color.Cyan);

                return true;
            }
            catch (Exception ex)
            {
                Utils.LogMessage($"[RoomShot] Render failed: {ex.GetType().Name} {ex.Message}", DebugLog, Color.Red);
                Utils.LogMessage("[RoomShot] If the exception happened at SetRenderTarget, you are likely off the graphics thread.", DebugLog, Color.Orange);

                try { gd.SetRenderTarget(null); } catch { }
                try { rt?.Dispose(); } catch { }
                rt = null; rtW = rtH = 0;
                return false;
            }
            finally
            {
                try { gd.SetRenderTarget(null); } catch { }

                try { if (prevTargets != null && prevTargets.Length > 0) gd.SetRenderTargets(prevTargets); } catch { }
                try { gd.Viewport = prevVP; } catch { }
                try { gd.ScissorRectangle = prevSc; } catch { }
                try { GameMain.Instance.ResetViewPort(); } catch { }
            }
        }

        // ---------------- INTERNAL SAVE CORE ----------------
        private static bool SaveCore(
            Character who,
            string filePath,
            Point? overrideRtSize,
            int padPx,
            float roomScale,
            bool writePngToDisk,
            Action onDone)
        {
            EnsurePumpStarted(); // MUST be called on main thread

            // Reset last result
            LastOk = false;
            LastBase64 = null;
            LastError = null;

            // Helper: complete on main thread exactly once
            void Complete(bool ok, string b64, string err)
            {
                PostToMainThread(() =>
                {
                    LastOk = ok;
                    LastBase64 = b64;
                    LastError = err;

                    if (!ok && !string.IsNullOrWhiteSpace(err))
                        Utils.LogMessage($"[RoomShot] Failed: {err}", DebugLog, Color.Red);

                    try { onDone?.Invoke(); }
                    catch (Exception ex)
                    {
                        Utils.LogMessage($"[RoomShot] onDone threw: {ex.GetType().Name} {ex.Message}", DebugLog, Color.Orange);
                    }
                });
            }

            // Render (main thread)
            RenderTarget2D rt = null;
            int rtW = 0, rtH = 0;

            bool rendered = false;
            try
            {
                rendered = TryRenderToTexture(who, out rt, out rtW, out rtH, padPx, roomScale);
            }
            catch (Exception ex)
            {
                rendered = false;
                LastError = $"TryRenderToTexture threw: {ex.GetType().Name} {ex.Message}";
            }

            // Early exit to avoid huge vision prompts
            if (rtW > MaxVisionWidth || rtH > MaxVisionHeight || (rtW * rtH) > MaxVisionPixels)
            {
                string msg = $"[RoomShot] Skip: RT too large ({rtW}x{rtH}={rtW * rtH:n0} px). " +
                            $"Limits: {MaxVisionWidth}x{MaxVisionHeight}, {MaxVisionPixels:n0} px.";
                Utils.LogMessage(msg, DebugLog, Color.Orange);

                try { rt.Dispose(); } catch { }

                Complete(false, null, msg);
                return false;
            }

            if (!rendered || rt == null || rtW <= 0 || rtH <= 0)
            {
                var err = LastError ?? "Render failed (TryRenderToTexture returned false).";
                Complete(false, null, err);
                try { rt?.Dispose(); } catch { }
                return false;
            }

            // Readback (main thread)
            Color[] pixels;
            try
            {
                pixels = new Color[rtW * rtH];
                rt.GetData(pixels);
            }
            catch (Exception ex)
            {
                try { rt.Dispose(); } catch { }
                Complete(false, null, $"GetData failed: {ex.GetType().Name} {ex.Message}");
                return false;
            }
            finally
            {
                // Always dispose RT to avoid GPU leaks
                try { rt.Dispose(); } catch { }
            }

            // Encode + (optional) write on a worker thread
            Task.Run(() =>
            {
                // Encode
                byte[] png = EncodePng(pixels, rtW, rtH);
                if (writePngToDisk && !string.IsNullOrWhiteSpace(filePath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(filePath) ?? ".");
                    File.WriteAllBytes(filePath, png);
                }
                return Convert.ToBase64String(png);
            })
            .ContinueWith(t =>
            {
                // IMPORTANT: never throw out of this continuation (or you can "lose" the callback path)
                try
                {
                    if (t.Status == TaskStatus.RanToCompletion)
                    {
                        Complete(true, t.Result, null);
                    }
                    else
                    {
                        var err = t.Exception?.GetBaseException()?.Message ?? "PNG encode task failed.";
                        Complete(false, null, err);
                    }
                }
                catch (Exception ex)
                {
                    // Last-resort: still complete
                    Complete(false, null, $"Continuation threw: {ex.GetType().Name} {ex.Message}");
                }
            }, TaskScheduler.Default);

            if (DebugLog)
                Utils.LogMessage($"[RoomShot] Queued encode (rt={rtW}x{rtH}) writeToDisk={writePngToDisk}", true, Color.LightGreen);

            return true;
        }

        // ---------------- LABELS ----------------
        private struct LabelEntry { public Vector2 ClientPos; public string Text; }

        private static List<LabelEntry> BuildLabels(Character who, Camera cam, Rectangle hullWorld)
        {
            var labels = new List<LabelEntry>(16);

            float cPxUp = CharLabelOffsetPx * GUI.Scale;

            foreach (var ch in Character.CharacterList)
            {
                if (ch == null || ch.Removed) continue;
                if (!IsInHull(hullWorld, ch.WorldPosition)) continue;

                Vector2 feet = cam.WorldToScreen(ch.WorldPosition);
                Vector2 anchorClient = feet - new Vector2(0f, cPxUp);

                string text = ReferenceEquals(ch, who) ? "You" : CharacterLabelText(ch);
                labels.Add(new LabelEntry { ClientPos = anchorClient, Text = text });
            }

            if (LabelImportantItems && ItemLabelTags != null && ItemLabelTags.Length > 0)
            {
                float iPxUp = ItemLabelOffsetPx * GUI.Scale;

                foreach (var it in Item.ItemList)
                {
                    if (it == null || it.Removed || it.ParentInventory != null) continue;
                    if (!IsInHull(hullWorld, it.WorldPosition)) continue;
                    if (!HasAnyTag(it, ItemLabelTags)) continue;

                    Vector2 center = cam.WorldToScreen(it.WorldPosition);
                    Vector2 anchorClient = center - new Vector2(0f, iPxUp);

                    string text = SafeItemName(it);
                    labels.Add(new LabelEntry { ClientPos = anchorClient, Text = text });
                }
            }

            return labels;
        }

        private static Rectangle ComputeLabelScissorRT(List<LabelEntry> labels, GUIFont font, Matrix clientToRT, Rectangle roomRectRT, int rtW, int rtH)
        {
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;

            foreach (var e in labels)
            {
                Vector2 sz = font.MeasureString(e.Text);
                float left   = e.ClientPos.X - sz.X * 0.5f;
                float top    = e.ClientPos.Y - sz.Y;
                float right  = left + sz.X;
                float bottom = top  + sz.Y;

                if (left < minX) minX = left;
                if (top < minY) minY = top;
                if (right > maxX) maxX = right;
                if (bottom > maxY) maxY = bottom;
            }

            if (float.IsInfinity(minX) || float.IsInfinity(minY))
                return roomRectRT;

            const float pad = 6f;

            Vector2 tl = new Vector2(minX - pad, minY - pad);
            Vector2 br = new Vector2(maxX + pad, maxY + pad);

            Vector2 tlRT = Vector2.Transform(tl, clientToRT);
            Vector2 brRT = Vector2.Transform(br, clientToRT);

            var labelRT = new Rectangle(
                (int)Math.Floor(Math.Min(tlRT.X, brRT.X)),
                (int)Math.Floor(Math.Min(tlRT.Y, brRT.Y)),
                (int)Math.Ceiling(Math.Abs(brRT.X - tlRT.X)),
                (int)Math.Ceiling(Math.Abs(brRT.Y - tlRT.Y)));

            var union = Rectangle.Union(roomRectRT, labelRT);
            union.Inflate(4, 4);
            return Rectangle.Intersect(union, new Rectangle(0, 0, rtW, rtH));
        }

        private static bool HasAnyTag(Item it, IEnumerable<Identifier> tags)
        {
            foreach (var tag in tags)
            {
                try { if (it.HasTag(tag)) return true; } catch { }
            }
            return false;
        }

        private static string SafeItemName(Item it)
        {
            try { return it?.Name ?? "Item"; } catch { return "Item"; }
        }

        private static string CharacterLabelText(Character ch)
        {
            try
            {
                if (ch?.Info?.Job == null) return ch?.Name ?? "";
                string role = AsText(ch.Info.Job.Name);
                return string.IsNullOrWhiteSpace(role) ? ch.Name : $"{ch.Name} — {role}";
            }
            catch { return ch?.Name ?? ""; }
        }

        private static string AsText(object obj)
        {
            if (obj == null) return "";
            if (obj is string s) return s;

            try { if (obj is Identifier id) return id.Value; } catch { }
            try { if (obj is LocalizedString ls) return ls.Value; } catch { }

            return obj.ToString() ?? "";
        }

        // ---------------- DRAW DELEGATE RESOLUTION ----------------
        private static bool _loggedDelegates;

        private static void EnsureDelegates()
        {
            if (s_drawItemNoCam == null)
            {
                var mi3 = typeof(Item).GetMethod("Draw",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, new[] { typeof(SpriteBatch), typeof(bool), typeof(bool) }, null);

                if (mi3 != null)
                {
                    s_drawItemNoCam = (item, sb) => mi3.Invoke(item, new object[] { sb, false, false });
                    Utils.LogMessage("[RoomShot] Using Item.Draw(SpriteBatch,bool,bool)", DebugLog, Color.LightGreen);
                }
                else
                {
                    var mi5 = typeof(Item).GetMethod("Draw",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new[] { typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Color?), typeof(float?) }, null);

                    if (mi5 != null)
                    {
                        s_drawItemNoCam = (item, sb) => mi5.Invoke(item, new object[] { sb, false, false, null, null });
                        Utils.LogMessage("[RoomShot] Using Item.Draw(SpriteBatch,bool,bool,Color?,float?)", DebugLog, Color.LightGreen);
                    }
                    else
                    {
                        Utils.LogMessage("[RoomShot] ERROR: Could not resolve Item.Draw overload.", DebugLog, Color.Red);
                    }
                }
            }

            if (s_drawCharacter == null)
            {
                var mi = typeof(Character).GetMethod("Draw",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, new[] { typeof(SpriteBatch), typeof(Camera) }, null);

                if (mi != null)
                {
                    s_drawCharacter = (ch, sb, cam) => mi.Invoke(ch, new object[] { sb, cam });
                    Utils.LogMessage("[RoomShot] Using Character.Draw(SpriteBatch,Camera)", DebugLog, Color.LightGreen);
                }
                else
                {
                    Utils.LogMessage("[RoomShot] ERROR: Could not resolve Character.Draw(SpriteBatch,Camera).", DebugLog, Color.Red);
                }
            }

            if (GameMain.ParticleManager != null)
            {
                var t = GameMain.ParticleManager.GetType();

                if (s_drawParticlesNoCam == null)
                {
                    var miNoCam = t.GetMethod("Draw",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new[] { typeof(SpriteBatch) }, null);

                    if (miNoCam != null)
                    {
                        s_drawParticlesNoCam = (pm, sb) => miNoCam.Invoke(pm, new object[] { sb });
                        Utils.LogMessage("[RoomShot] ParticleManager.Draw(SpriteBatch) not found.", DebugLog, Color.Orange);
                    }
                }

                if (s_drawParticlesCam == null)
                {
                    var miCam = t.GetMethod("Draw",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new[] { typeof(SpriteBatch), typeof(Camera) }, null);

                    if (miCam != null)
                    {
                        s_drawParticlesCam = (pm, sb, cam) => miCam.Invoke(pm, new object[] { sb, cam });
                        Utils.LogMessage("[RoomShot] Using ParticleManager.Draw(SpriteBatch,Camera)", DebugLog, Color.LightGreen);
                    }
                    else
                    {
                        Utils.LogMessage("[RoomShot] ParticleManager.Draw(SpriteBatch,Camera) not found.", DebugLog, Color.Orange);
                    }
                }
            }

            if (!_loggedDelegates)
            {
                _loggedDelegates = true;
                Utils.LogMessage($"[RoomShot] Delegates: item={(s_drawItemNoCam!=null)} char={(s_drawCharacter!=null)} pmNoCam={(s_drawParticlesNoCam!=null)} pmCam={(s_drawParticlesCam!=null)}",
                                 DebugLog, Color.Cyan);
            }
        }

        // ---------------- HULL / MATH ----------------
        private static Rectangle GetHullWorldRectValidated(Hull h, Vector2 mustContain)
        {
            Rectangle wr = GetHullWorldRectRaw(h);
            if (wr.Contains(new Point((int)mustContain.X, (int)mustContain.Y))) return wr;

            var alt = new Rectangle(wr.X, wr.Y - wr.Height, wr.Width, wr.Height);
            if (alt.Contains(new Point((int)mustContain.X, (int)mustContain.Y)))
            {
                Utils.LogMessage("[RoomShot] Adjusted hull Y by -Height to correct bottom-anchored rect.", DebugLog, Color.Orange);
                return alt;
            }

            var expand = new Rectangle(wr.X - 8, wr.Y - 8, wr.Width + 16, wr.Height + 16);
            return expand;
        }

        private static Rectangle GetHullWorldRectRaw(Hull h)
        {
            var piWorld = typeof(Hull).GetProperty("WorldRect", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (piWorld?.GetValue(h) is Rectangle wr) return NormalizeRect(wr);

            var piRect = typeof(Hull).GetProperty("Rect", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Rectangle lr = piRect != null ? (Rectangle)piRect.GetValue(h) : Rectangle.Empty;

            var sub = h.Submarine ?? Submarine.MainSub;
            Vector2 subPos = sub?.Position ?? Vector2.Zero;

            return NormalizeRect(new Rectangle(lr.X + (int)subPos.X, lr.Y + (int)subPos.Y, lr.Width, lr.Height));
        }

        private static Hull ResolveHull(Character ch)
        {
            Hull current = ch.CurrentHull;
            if (current != null)
            {
                var wr = GetHullWorldRectValidated(current, ch.WorldPosition);
                if (wr.Contains(new Point((int)ch.WorldPosition.X, (int)ch.WorldPosition.Y)))
                    return current;
            }

            Vector2 feet = ch.WorldPosition;
            Vector2 head = feet + new Vector2(0f, +150f);
            Vector2 mid  = (feet + head) * 0.5f;

            var hFeet = Hull.FindHull(feet, useWorldCoordinates: true);
            var hMid  = Hull.FindHull(mid,  useWorldCoordinates: true);
            var hHead = Hull.FindHull(head, useWorldCoordinates: true);

            Hull[] cands = { hFeet, hMid, hHead, current };
            var best = cands.Where(h => h != null)
                            .GroupBy(h => h)
                            .OrderByDescending(g => g.Count())
                            .Select(g => g.Key)
                            .FirstOrDefault();

            return best ?? current;
        }

        private static Rectangle ProjectHullToClient(Rectangle world, Camera cam, bool clampToScreen, int vpW, int vpH)
        {
            Vector2[] pts =
            {
                new Vector2(world.Left,  world.Top),
                new Vector2(world.Right, world.Top),
                new Vector2(world.Right, world.Bottom),
                new Vector2(world.Left,  world.Bottom)
            };

            float minX=float.PositiveInfinity, minY=float.PositiveInfinity, maxX=float.NegativeInfinity, maxY=float.NegativeInfinity;
            foreach (var w in pts)
            {
                var s = cam.WorldToScreen(w);
                if (s.X < minX) minX = s.X; if (s.Y < minY) minY = s.Y;
                if (s.X > maxX) maxX = s.X; if (s.Y > maxY) maxY = s.Y;
            }
            if (float.IsInfinity(minX) || float.IsInfinity(minY)) return Rectangle.Empty;

            var r = new Rectangle((int)Math.Floor(minX), (int)Math.Floor(minY),
                                  (int)Math.Ceiling(maxX - minX), (int)Math.Ceiling(maxY - minY));
            return clampToScreen ? Rectangle.Intersect(r, new Rectangle(0, 0, vpW, vpH)) : r;
        }

        private static Rectangle NormalizeRect(Rectangle r)
            => new Rectangle(Math.Min(r.Left, r.Right), Math.Min(r.Top, r.Bottom), Math.Abs(r.Width), Math.Abs(r.Height));

        private static bool IsInHull(Rectangle hullWorld, Vector2 worldPos)
            => hullWorld.Contains(new Point((int)worldPos.X, (int)worldPos.Y));

        // ---------------- tiny debug draw ----------------
        private static void EnsurePixel(GraphicsDevice gd)
        {
            if (_pixel != null) return;
            _pixel = new Texture2D(gd, 1, 1);
            _pixel.SetData(new[] { Color.White });
        }

        private static void DrawDotClient(SpriteBatch sb, Vector2 clientPos, Color c)
        {
            EnsurePixel(sb.GraphicsDevice);
            sb.Draw(_pixel, new Rectangle((int)clientPos.X - 2, (int)clientPos.Y - 2, 4, 4), c);
        }

        // --- main-thread callback queue ---
        private static readonly ConcurrentQueue<Action> s_mainThreadQueue = new ConcurrentQueue<Action>();
        private static bool s_pumpStarted;

        private static IEnumerable<CoroutineStatus> MainThreadPump()
        {
            while (true)
            {
                while (s_mainThreadQueue.TryDequeue(out var a))
                {
                    try { a?.Invoke(); }
                    catch (Exception ex)
                    {
                        Utils.LogMessage($"[RoomShot] MainThread callback threw: {ex.GetType().Name} {ex.Message}", DebugLog, Color.Orange);
                    }
                }
                yield return CoroutineStatus.Running;
            }
        }

        private static void EnsurePumpStarted()
        {
            if (s_pumpStarted) return;
            s_pumpStarted = true;
            CoroutineManager.StartCoroutine(MainThreadPump(), "RoomShotCallbackPump");
        }

        private static void PostToMainThread(Action a)
        {
            if (a == null) return;
            s_mainThreadQueue.Enqueue(a);
        }

        // ---------------- PNG ENCODER (merged from ImageB64) ----------------

        private static byte[] EncodePng(Color[] pixels, int w, int h)
        {
            // Raw scanlines: [filter=0][RGBA...]
            byte[] raw = new byte[h * (1 + w * 4)];
            int dst = 0;

            for (int y = 0; y < h; y++)
            {
                raw[dst++] = 0; // filter type 0
                int rowStart = y * w;
                for (int x = 0; x < w; x++)
                {
                    Color c = pixels[rowStart + x];
                    raw[dst++] = c.R;
                    raw[dst++] = c.G;
                    raw[dst++] = c.B;
                    raw[dst++] = c.A;
                }
            }

            byte[] compressed = ZlibCompress(raw);

            using var ms = new MemoryStream(8 + 1024 + compressed.Length);

            // PNG signature
            ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);

            // IHDR
            byte[] ihdr = new byte[13];
            WriteU32BE(ihdr, 0, (uint)w);
            WriteU32BE(ihdr, 4, (uint)h);
            ihdr[8]  = 8; // bit depth
            ihdr[9]  = 6; // RGBA
            ihdr[10] = 0; // compression
            ihdr[11] = 0; // filter
            ihdr[12] = 0; // interlace
            WriteChunk(ms, "IHDR", ihdr);

            // IDAT
            WriteChunk(ms, "IDAT", compressed);

            // IEND
            WriteChunk(ms, "IEND", Array.Empty<byte>());

            return ms.ToArray();
        }

        private static byte[] ZlibCompress(byte[] data)
        {
            using var outMs = new MemoryStream();

            // Prefer ZLibStream if present (.NET 6+)
            Type zlibStreamType = Type.GetType("System.IO.Compression.ZLibStream, System.IO.Compression");
            if (zlibStreamType != null)
            {
                var ctor = zlibStreamType.GetConstructor(new[] { typeof(Stream), typeof(CompressionLevel), typeof(bool) });
                if (ctor != null)
                {
                    using (var zs = (Stream)ctor.Invoke(new object[] { outMs, CompressionLevel.Optimal, true }))
                    {
                        zs.Write(data, 0, data.Length);
                    }
                    return outMs.ToArray();
                }
            }

            // Fallback: zlib header + deflate + adler32
            outMs.WriteByte(0x78);
            outMs.WriteByte(0x9C);

            using (var ds = new DeflateStream(outMs, CompressionLevel.Optimal, leaveOpen: true))
            {
                ds.Write(data, 0, data.Length);
            }

            uint adler = Adler32(data);
            outMs.WriteByte((byte)((adler >> 24) & 0xFF));
            outMs.WriteByte((byte)((adler >> 16) & 0xFF));
            outMs.WriteByte((byte)((adler >> 8) & 0xFF));
            outMs.WriteByte((byte)(adler & 0xFF));

            return outMs.ToArray();
        }

        private static void WriteChunk(Stream s, string type, byte[] data)
        {
            byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);

            WriteU32BE(s, (uint)data.Length);
            s.Write(typeBytes, 0, 4);
            if (data.Length > 0) s.Write(data, 0, data.Length);

            uint crc = Crc32(typeBytes, data);
            WriteU32BE(s, crc);
        }

        private static void WriteU32BE(Stream s, uint v)
        {
            s.WriteByte((byte)((v >> 24) & 0xFF));
            s.WriteByte((byte)((v >> 16) & 0xFF));
            s.WriteByte((byte)((v >> 8) & 0xFF));
            s.WriteByte((byte)(v & 0xFF));
        }

        private static void WriteU32BE(byte[] b, int off, uint v)
        {
            b[off + 0] = (byte)((v >> 24) & 0xFF);
            b[off + 1] = (byte)((v >> 16) & 0xFF);
            b[off + 2] = (byte)((v >> 8) & 0xFF);
            b[off + 3] = (byte)(v & 0xFF);
        }

        // ---------- CRC32 ----------
        private static readonly uint[] _crcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                t[i] = c;
            }
            return t;
        }

        private static uint Crc32(byte[] type, byte[] data)
        {
            uint c = 0xFFFFFFFFu;

            for (int i = 0; i < type.Length; i++)
                c = _crcTable[(c ^ type[i]) & 0xFF] ^ (c >> 8);

            for (int i = 0; i < data.Length; i++)
                c = _crcTable[(c ^ data[i]) & 0xFF] ^ (c >> 8);

            return c ^ 0xFFFFFFFFu;
        }

        // ---------- Adler32 ----------
        private static uint Adler32(byte[] data)
        {
            const uint MOD = 65521;
            uint a = 1, b = 0;
            for (int i = 0; i < data.Length; i++)
            {
                a = (a + data[i]) % MOD;
                b = (b + a) % MOD;
            }
            return (b << 16) | a;
        }
    }
}
