using AI_NPCs.Shared.AI.Objectives;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
[assembly: IgnoresAccessChecksTo("DedicatedServer")]

namespace AI_NPCs;

public partial class Plugin : IAssemblyPlugin {
	private static Harmony clientHarmony;
	private static double nextDebugSettingsReadTime;
	private static bool cachedDebugOrders;
	private static bool cachedDebugCombatOrders;
	private static bool cachedDebugHelmNavigationOverlay;
	private static bool cachedDebugTerrainRouteGenerationThrottle;
	private static bool debugDrawFailureLogged;
	private static bool combatDebugDrawFailureLogged;
	private static bool helmDebugDrawFailureLogged;
	private static int lastLoggedHelmCollisionSequence;
	private static double nextHelmCollisionLogTime;
	private static bool fpsDropFailureLogged;
	private static string lastConsoleLine = "";
	private static string windowStartConsoleLine = "";
	private static double fpsWindowElapsed;
	private static int fpsWindowFrames;
	private static double fpsWindowWorstDelta;
	private static double previousWindowFps;
	private static double nextFpsDropReportTime;
	private const int HelmDebugMaximumPointsPerCollection = 384;
	private const int HelmDebugMaximumRouteSegments = 512;
	private static readonly Identifier HuntOrderIdentifier = "hunt".ToIdentifier();
	private static readonly Identifier HoldPositionOrderIdentifier = "hold_position".ToIdentifier();
	private static int cachedHelmLabelSequence = -1;
	private static string cachedHelmLabel = string.Empty;
	private static float cachedHelmLabelHeight;
	// Keep the detailed telemetry construction available for later diagnostics,
	// but show only the first submarine-attached status line during normal debug use.
	private static bool ShowExtendedHelmTelemetry => false;

	public void Initialize() {
		LuaCsLogger.LogMessage($"Patching Client");
		PatchShared();
	}

	public void PreInitPatching() { }

	public void OnLoadCompleted() {
		LuaCsLogger.LogMessage("[AI_NPC Orders/STEP] AI NPCs plugin loaded");
		AIObjectiveFindSafetyDoorAssistBridge.LogLoaded();
		try
		{
			clientHarmony = new Harmony(ModIdentifier + ".ClientDebugDraw");
			var hudDraw = AccessTools.Method(typeof(CharacterHUD), "Draw", new[] { typeof(SpriteBatch), typeof(Character), typeof(Camera) });
			if (hudDraw != null)
			{
				clientHarmony.Patch(hudDraw, postfix: new HarmonyMethod(typeof(Plugin), nameof(DrawOrderDebugPostfix)));
				LuaCsLogger.LogMessage("[AI_NPC Orders/STEP] order debug overlay patch active");
			}
			else
			{
				LuaCsLogger.LogMessage("[AI_NPC Orders/FAIL] CharacterHUD.Draw(SpriteBatch, Character, Camera) not found; order debug overlays disabled");
			}

			var gameScreenDrawMap = AccessTools.Method(typeof(GameScreen), "DrawMap", new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(double) });
			if (gameScreenDrawMap != null)
			{
				clientHarmony.Patch(gameScreenDrawMap, postfix: new HarmonyMethod(typeof(Plugin), nameof(DrawGameScreenHelmDebugPostfix)));
				LuaCsLogger.LogMessage(
					"[AI_NPC HELM/C#/STEP] game-screen helm debug overlay patch active " +
					AIObjectiveHelm.ImplementationVersion +
					" (freecam compatible)");
			}
			else
			{
				LuaCsLogger.LogMessage("[AI_NPC HELM/C#/FAIL] GameScreen.DrawMap(GraphicsDevice, SpriteBatch, double) not found; helm navigation debug overlay disabled");
			}

			var gameScreenUpdate = AccessTools.Method(typeof(GameScreen), "Update", new[] { typeof(double) });
			if (gameScreenUpdate != null)
			{
				clientHarmony.Patch(gameScreenUpdate, postfix: new HarmonyMethod(typeof(Plugin), nameof(GameScreenUpdatePostfix)));
				LuaCsLogger.LogMessage("[AI_NPC Orders/STEP] FPS drop console snapshot patch active");
			}
			else
			{
				LuaCsLogger.LogMessage("[AI_NPC Orders/FAIL] GameScreen.Update(double) not found; FPS drop console snapshot disabled");
			}

			var gameScreenGuiUpdate = AccessTools.Method(typeof(GameScreen), "AddToGUIUpdateList", Type.EmptyTypes);
			if (gameScreenGuiUpdate != null)
			{
				clientHarmony.Patch(gameScreenGuiUpdate, postfix: new HarmonyMethod(typeof(Plugin), nameof(GameScreenGUIUpdatePostfix)));
			}
			else
			{
				LuaCsLogger.LogMessage("[AI_NPC Bestiary/FAIL] GameScreen.AddToGUIUpdateList() not found; bestiary screen disabled");
			}

			int consolePatchCount = 0;
			foreach (var method in AccessTools.GetDeclaredMethods(typeof(DebugConsole)))
			{
				if (method.Name != "NewMessage") { continue; }
				var parameters = method.GetParameters();
				if (parameters.Length == 0) { continue; }
				if (parameters[0].ParameterType != typeof(string) && parameters[0].ParameterType != typeof(LocalizedString)) { continue; }
				clientHarmony.Patch(method, prefix: new HarmonyMethod(typeof(Plugin), nameof(DebugConsoleNewMessagePrefix)));
				consolePatchCount++;
			}
			LuaCsLogger.LogMessage("[AI_NPC Orders/STEP] console line snapshot patch active; overloads=" + consolePatchCount);
		}
		catch (Exception ex)
		{
			LuaCsLogger.LogMessage("[AI_NPC Orders/FAIL] client diagnostic patch failed: " + ex.Message);
		}
	}

	public void Dispose() {
		AI_NPCs.Client.BestiaryScreen.Close();
		AI_NPCs.Shared.Bestiary.BestiaryDiscoveryService.Shutdown();
		AI_NPCs.Shared.Memory.AIMemoryService.Dispose();
		ChatGPTAppServerBridge.Dispose();
		AINPCsExtraOrders.Shutdown();
		AIObjectiveHelm.HelmDebugOverlayEnabled = false;
		AIObjectiveHelm.HelmDebugSnapshotsEnabled = false;
		clientHarmony?.UnpatchSelf();
		clientHarmony = null;
	}

	private static void GameScreenGUIUpdatePostfix()
	{
		AI_NPCs.Client.BestiaryScreen.AddToGUIUpdateList();
	}

	private static void DebugConsoleNewMessagePrefix(object __0)
	{
		try
		{
			// Console normalization exists only for FPS/order diagnostics. Avoid
			// touching every DebugConsole message while those diagnostics are off.
			if (!cachedDebugOrders && Timing.TotalTime < nextDebugSettingsReadTime) { return; }
			RefreshDebugSettings();
			if (!cachedDebugOrders) { return; }
			string line = (__0 ?? "").ToString() ?? "";
			if (string.IsNullOrWhiteSpace(line)) { return; }
			if (line.StartsWith("[AI_NPC FPSDrop/", StringComparison.Ordinal)) { return; }
			lastConsoleLine = TrimConsoleLine(line);
		}
		catch
		{
			// This hook is diagnostic only; never let it interfere with console output.
		}
	}

	private static void GameScreenUpdatePostfix(double deltaTime)
	{
		try
		{
			// Keep config file I/O on the update path. Draw callbacks consume only
			// the cached switches so enabling a debug overlay cannot stall rendering.
			RefreshDebugSettings();
			AI_NPCs.Client.BestiaryScreen.UpdateInput();
			if (!IsDebugOrdersEnabled())
			{
				ResetFpsDropWindow();
				return;
			}
			if (deltaTime <= 0.0 || double.IsNaN(deltaTime) || double.IsInfinity(deltaTime)) { return; }

			double clampedDelta = Math.Min(deltaTime, 5.0);
			if (fpsWindowFrames == 0)
			{
				windowStartConsoleLine = lastConsoleLine;
			}

			fpsWindowElapsed += clampedDelta;
			fpsWindowFrames++;
			fpsWindowWorstDelta = Math.Max(fpsWindowWorstDelta, clampedDelta);

			if (fpsWindowElapsed < 1.0) { return; }

			double currentFps = fpsWindowFrames / Math.Max(0.001, fpsWindowElapsed);
			bool drasticAbsoluteDrop = currentFps <= 35.0;
			bool drasticRelativeDrop = previousWindowFps >= 45.0 && currentFps <= previousWindowFps * 0.75;
			bool shouldReport = drasticAbsoluteDrop || drasticRelativeDrop;
			double now = Timing.TotalTime;
			if (shouldReport && now >= nextFpsDropReportTime)
			{
				nextFpsDropReportTime = now + 3.0;
				ReportFpsDrop(currentFps);
			}

			previousWindowFps = currentFps;
			fpsWindowElapsed = 0.0;
			fpsWindowFrames = 0;
			fpsWindowWorstDelta = 0.0;
			windowStartConsoleLine = lastConsoleLine;
		}
		catch (Exception ex)
		{
			if (fpsDropFailureLogged) { return; }
			fpsDropFailureLogged = true;
			LuaCsLogger.LogMessage("[AI_NPC FPSDrop/FAIL] FPS drop tracker failed: " + ex.Message);
		}
	}

	private static void ReportFpsDrop(double currentFps)
	{
		string previousText = previousWindowFps > 0.0 ? previousWindowFps.ToString("0.0") : "n/a";
		string startLine = string.IsNullOrWhiteSpace(windowStartConsoleLine) ? "<none>" : windowStartConsoleLine;
		string lastLine = string.IsNullOrWhiteSpace(lastConsoleLine) ? "<none>" : lastConsoleLine;
		string message = "[AI_NPC FPSDrop/STEP] 1s average FPS drop detected; fps=" +
			currentFps.ToString("0.0") +
			" previous=" + previousText +
			" worstFrameMs=" + (fpsWindowWorstDelta * 1000.0).ToString("0") +
			" windowStartConsole=\"" + startLine + "\"" +
			" lastConsole=\"" + lastLine + "\"";
		DebugConsole.NewMessage(message, Color.Orange, false);
	}

	private static void ResetFpsDropWindow()
	{
		fpsWindowElapsed = 0.0;
		fpsWindowFrames = 0;
		fpsWindowWorstDelta = 0.0;
		previousWindowFps = 0.0;
		windowStartConsoleLine = lastConsoleLine;
	}

	private static string TrimConsoleLine(string line)
	{
		line = line.Replace("\r", " ").Replace("\n", " ").Trim();
		if (line.Length > 320)
		{
			line = line.Substring(0, 317) + "...";
		}
		return line;
	}

	private static void DrawOrderDebugPostfix(SpriteBatch spriteBatch, Character character, Camera cam)
	{
		if (GUI.DisableHUD) { return; }
		if (IsDebugOrdersEnabled())
		{
			try
			{
				DrawMiningPerchMarkers(spriteBatch, cam);
			}
			catch (Exception ex)
			{
				if (!debugDrawFailureLogged)
				{
					debugDrawFailureLogged = true;
					LuaCsLogger.LogMessage("[AI_NPC Orders/FAIL] order debug overlay draw failed: " + ex.Message);
				}
			}
		}
	}

	private static void DrawGameScreenHelmDebugPostfix(GameScreen __instance, SpriteBatch spriteBatch)
	{
		bool batchBegun = false;
		try
		{
			bool combatOverlayEnabled = IsDebugCombatOrdersEnabled();
			bool helmOverlayEnabled = IsHelmNavigationOverlayEnabled();
			bool terrainThrottleEnabled = IsTerrainRouteGenerationThrottleEnabled();
			if (!combatOverlayEnabled && !helmOverlayEnabled && !terrainThrottleEnabled) { return; }
			var marker = AIObjectiveHelm.GetHelmCollisionDebugMarker();
			var evasiveSnapshot = helmOverlayEnabled
				? AIObjectiveHelm.GetEvasiveManeuverDebugSnapshot()
				: null;
			// The global menu switch may be enabled before a terrain Helm objective
			// starts (or after it finishes). Do not open a SpriteBatch unless there is
			// retained geometry that this frame can actually draw. Combat orders are
			// evaluated live below, so their enabled overlay owns a single game-screen
			// pass even when no controlled-character HUD exists (for example, freecam).
			if (!combatOverlayEnabled && marker == null && evasiveSnapshot == null) { return; }
			LogHelmCollisionMarker(marker);
			if (GUI.DisableHUD || spriteBatch == null) { return; }

			Camera cam = __instance?.Cam;
			if (cam == null) { return; }

			// DrawMap has finished all of its own SpriteBatch passes. Start a
			// dedicated screen-space pass so this overlay does not depend on a
			// controlled character or CharacterHUD.Draw being invoked.
			spriteBatch.Begin(
				SpriteSortMode.Deferred,
				BlendState.NonPremultiplied,
				GUI.SamplerState,
				DepthStencilState.None);
			batchBegun = true;
			DrawHelmCollisionMarker(spriteBatch, cam, marker);
			if (evasiveSnapshot != null)
			{
				DrawEvasiveManeuverDebugSnapshot(spriteBatch, cam, evasiveSnapshot);
			}
			if (combatOverlayEnabled)
			{
				try
				{
					DrawCombatOrderRangeCircles(spriteBatch, cam);
				}
				catch (Exception ex)
				{
					if (!combatDebugDrawFailureLogged)
					{
						combatDebugDrawFailureLogged = true;
						LuaCsLogger.LogMessage("[AI_NPC Combat Orders/FAIL] range circle draw failed: " + ex.Message);
					}
				}
			}
		}
		catch (Exception ex)
		{
			if (!helmDebugDrawFailureLogged)
			{
				helmDebugDrawFailureLogged = true;
				LuaCsLogger.LogMessage("[AI_NPC Debug Overlay/FAIL] game-screen debug overlay draw failed: " + ex.Message);
			}
		}
		finally
		{
			if (batchBegun)
			{
				try
				{
					spriteBatch.End();
				}
				catch (Exception ex)
				{
					if (!helmDebugDrawFailureLogged)
					{
						helmDebugDrawFailureLogged = true;
						LuaCsLogger.LogMessage("[AI_NPC Debug Overlay/FAIL] game-screen debug overlay batch end failed: " + ex.Message);
					}
				}
			}
		}
	}

	private static void DrawEvasiveManeuverDebugSnapshot(
		SpriteBatch spriteBatch,
		Camera cam,
		AIObjectiveHelm.EvasiveManeuverDebugSnapshot snapshot)
	{
		if (spriteBatch == null || cam == null || snapshot == null) { return; }

		Rectangle viewport = GetExpandedViewport(spriteBatch, 160);
		Color terrainKeepoutColor = new Color(255, 145, 55, 115);
		Color detectionColor = new Color(80, 175, 255, 150);
		Color weaponColor = new Color(255, 205, 70, 185);
		Color threatColor = new Color(255, 95, 70, 220);
		Color primaryColor = new Color(255, 45, 45, 255);
		Color predictionColor = new Color(255, 145, 75, 190);
		Color spawnColor = new Color(200, 80, 255, 170);
		Color packColor = new Color(255, 190, 60, 220);
		Color actualVelocityColor = new Color(215, 235, 255, 210);
		Color desiredColor = new Color(70, 255, 135, 255);
		Color immediateColor = new Color(80, 235, 255, 255);
		Color engagementColor = new Color(255, 235, 95, 255);
		Color turretColor = new Color(235, 120, 255, 255);
		Color turretSafeColor = new Color(90, 230, 160, 190);
		Color turretBlockedColor = new Color(255, 80, 80, 190);

		// Exact root-configuration polygons from the evasive MPC field. These are
		// already inflated by the configured two-envelope tactical margin, so the
		// overlay shows the same forbidden space the optimizer sees.
		foreach (Vector2[] polygon in snapshot.TerrainKeepoutPolygonsWorld ?? Array.Empty<Vector2[]>())
		{
			DrawWorldClosedPolygon(
				spriteBatch,
				cam,
				polygon,
				terrainKeepoutColor,
				1.25f,
				viewport);
		}

		DrawWorldCircle(
			spriteBatch,
			cam,
			snapshot.RootWorld,
			snapshot.DetectionRadiusWorld,
			detectionColor,
			1.5f,
			viewport);
		DrawWorldCircle(
			spriteBatch,
			cam,
			snapshot.RootWorld,
			snapshot.WeaponRangeWorld,
			weaponColor,
			1.5f,
			viewport);

		foreach (var threat in snapshot.Threats ?? Array.Empty<AIObjectiveHelm.EvasiveThreatDebugInfo>())
		{
			if (!IsValidVector(threat.PositionWorld) ||
				!IsValidVector(threat.PredictedPositionWorld))
			{
				continue;
			}
			Color color = threat.Primary ? primaryColor : threatColor;
			Vector2 startScreen = cam.WorldToScreen(threat.PositionWorld);
			Vector2 predictedScreen = cam.WorldToScreen(threat.PredictedPositionWorld);
			if (ScreenSegmentVisible(viewport, startScreen, predictedScreen))
			{
				GUI.DrawLine(
					spriteBatch,
					startScreen,
					predictedScreen,
					predictionColor,
					0f,
					threat.Primary ? 2.5f : 1.25f);
			}
			DrawWorldPointBox(
				spriteBatch,
				cam,
				threat.PositionWorld,
				threat.Primary ? 48f : 30f,
				color,
				threat.Primary ? 3f : 1.5f);
			DrawWorldPointBox(
				spriteBatch,
				cam,
				threat.PredictedPositionWorld,
				threat.Primary ? 28f : 18f,
				predictionColor,
				1.25f);
			if (threat.Primary && ScreenPointVisible(viewport, startScreen))
			{
				string threatLabel =
					$"{threat.Species}#{threat.CharacterId} hit={threat.PeakStructuralHit:0.0} " +
					$"pressure={threat.StructuralPressurePerSecond:0.0} danger={threat.StructuralThreatScore:0.0} " +
					$"profile={(threat.StructuralProfileAvailable ? "complete" : "mass-fallback")} " +
					$"range={threat.DistanceWorld:0} maxV={threat.EstimatedMaximumSpeed:0.00}";
				GUI.DrawString(
					spriteBatch,
					startScreen + new Vector2(12f, -24f),
					threatLabel,
					Color.White,
					font: GUIStyle.SmallFont);
			}
		}

		foreach (Vector2 spawn in snapshot.SpawnPointWorld ?? Array.Empty<Vector2>())
		{
			if (!IsValidVector(spawn)) { continue; }
			Vector2 screen = cam.WorldToScreen(spawn);
			if (!ScreenPointVisible(viewport, screen)) { continue; }
			GUI.DrawLine(spriteBatch, screen - new Vector2(6f, 6f), screen + new Vector2(6f, 6f), spawnColor, 0f, 1.5f);
			GUI.DrawLine(spriteBatch, screen + new Vector2(-6f, 6f), screen + new Vector2(6f, -6f), spawnColor, 0f, 1.5f);
		}

		if (IsValidVector(snapshot.PackCenterWorld) && snapshot.TotalThreatCount > 0)
		{
			DrawWorldPointBox(spriteBatch, cam, snapshot.PackCenterWorld, 36f, packColor, 2f);
		}

		Vector2 rootScreen = cam.WorldToScreen(snapshot.RootWorld);
		Vector2 actualEnd = snapshot.RootWorld + snapshot.ActualVelocityWorldPerSecond;
		if (IsValidVector(actualEnd))
		{
			Vector2 actualScreen = cam.WorldToScreen(actualEnd);
			if (ScreenSegmentVisible(viewport, rootScreen, actualScreen))
			{
				GUI.DrawLine(spriteBatch, rootScreen, actualScreen, actualVelocityColor, 0f, 2f);
			}
		}

		Vector2 desiredEnd = snapshot.RootWorld + snapshot.DesiredVelocityWorldPerSecond;
		if (IsValidVector(desiredEnd))
		{
			Vector2 desiredScreen = cam.WorldToScreen(desiredEnd);
			if (ScreenSegmentVisible(viewport, rootScreen, desiredScreen))
			{
				GUI.DrawLine(spriteBatch, rootScreen, desiredScreen, desiredColor, 0f, 3f);
			}
		}

		if (IsValidVector(snapshot.ImmediateTargetWorld))
		{
			DrawWorldPointBox(spriteBatch, cam, snapshot.ImmediateTargetWorld, 34f, immediateColor, 2.5f);
		}
		if (IsValidVector(snapshot.EngagementTargetWorld))
		{
			DrawWorldPointBox(spriteBatch, cam, snapshot.EngagementTargetWorld, 42f, engagementColor, 2.5f);
		}

		foreach (var candidate in snapshot.TurretCandidates ?? Array.Empty<AIObjectiveHelm.EvasiveTurretDebugInfo>())
		{
			if (!IsValidVector(candidate.CandidateRootWorld)) { continue; }
			Color candidateColor = candidate.Selected
				? turretColor
				: candidate.TerrainSafe ? turretSafeColor : turretBlockedColor;
			Vector2 candidateScreen = cam.WorldToScreen(candidate.CandidateRootWorld);
			if (ScreenSegmentVisible(viewport, rootScreen, candidateScreen))
			{
				GUI.DrawLine(
					spriteBatch,
					rootScreen,
					candidateScreen,
					candidateColor,
					0f,
					candidate.Selected ? 2.5f : 1f);
			}
			DrawWorldPointBox(
				spriteBatch,
				cam,
				candidate.CandidateRootWorld,
				candidate.Selected ? 42f : 24f,
				candidateColor,
				candidate.Selected ? 2.5f : 1.25f);
		}

		if (snapshot.SelectedTurretId >= 0 && IsValidVector(snapshot.SelectedTurretWorld))
		{
			DrawWorldPointBox(spriteBatch, cam, snapshot.SelectedTurretWorld, 28f, turretColor, 2.5f);
			Vector2 turretScreen = cam.WorldToScreen(snapshot.SelectedTurretWorld);
			float arcLength = Math.Max(600f, snapshot.WeaponRangeWorld);
			foreach (Vector2 direction in snapshot.SelectedArcDirections ?? Array.Empty<Vector2>())
			{
				if (!IsValidVector(direction) || direction.LengthSquared() <= 0.000001f) { continue; }
				Vector2 arcScreen = cam.WorldToScreen(snapshot.SelectedTurretWorld + direction * arcLength);
				if (ScreenSegmentVisible(viewport, turretScreen, arcScreen))
				{
					GUI.DrawLine(spriteBatch, turretScreen, arcScreen, turretColor * 0.25f, 0f, 1f);
				}
			}
			Vector2 selectedArcEnd = snapshot.SelectedTurretWorld + snapshot.SelectedArcDirection * arcLength;
			Vector2 selectedArcScreen = cam.WorldToScreen(selectedArcEnd);
			if (ScreenSegmentVisible(viewport, turretScreen, selectedArcScreen))
			{
				GUI.DrawLine(spriteBatch, turretScreen, selectedArcScreen, turretColor, 0f, 3f);
			}
		}

		Vector2 labelPosition = rootScreen + new Vector2(18f, -110f);
		string timeText = float.IsNaN(snapshot.TimeToWeaponRange) || float.IsInfinity(snapshot.TimeToWeaponRange)
			? "inf"
			: snapshot.TimeToWeaponRange.ToString("0.00");
		string clearanceText = float.IsNaN(snapshot.TerrainClearanceWorld) || float.IsInfinity(snapshot.TerrainClearanceWorld)
			? "inf"
			: snapshot.TerrainClearanceWorld.ToString("0");
		string turretClearanceText = float.IsNaN(snapshot.SelectedTurretTerrainClearanceWorld) ||
			float.IsInfinity(snapshot.SelectedTurretTerrainClearanceWorld)
			? "inf"
			: snapshot.SelectedTurretTerrainClearanceWorld.ToString("0");
		string label =
			$"EVASIVE #{snapshot.Sequence} mode={snapshot.TacticalMode} " +
			$"threats={snapshot.TotalThreatCount} packs={snapshot.PackCount} turrets={snapshot.TurretCount}\n" +
			$"selected={snapshot.SelectedTurretId} rank={snapshot.SelectedTurretRank} " +
			$"turretClear={turretClearanceText} behind={snapshot.CreatureBehind} " +
			$"constrained={snapshot.TerrainConstrained}\n" +
			$"range={snapshot.PrimaryDistanceWorld:0} t2700={timeText}s " +
			$"terrain={snapshot.TerrainEnvelopeFactor:0.00}env release={snapshot.TerrainReleaseFactor:0.00} " +
			$"clear={clearanceText}\n" +
			$"obstacles={snapshot.TerrainObstacleCount} P={snapshot.TerrainPermanentCount} " +
			$"D={snapshot.TerrainDestructibleCount} S={snapshot.TerrainStructureCount}\n" +
			TrimConsoleLine(snapshot.Status);
		GUI.DrawString(spriteBatch, labelPosition + Vector2.One, label, Color.Black * 0.9f, font: GUIStyle.SmallFont);
		GUI.DrawString(spriteBatch, labelPosition, label, Color.White, font: GUIStyle.SmallFont);
	}

	private static void DrawWorldClosedPolygon(
		SpriteBatch spriteBatch,
		Camera cam,
		Vector2[] polygon,
		Color color,
		float thickness,
		Rectangle viewport)
	{
		if (spriteBatch == null || cam == null || polygon == null || polygon.Length < 2)
		{
			return;
		}
		for (int index = 0; index < polygon.Length; index++)
		{
			Vector2 first = polygon[index];
			Vector2 second = polygon[(index + 1) % polygon.Length];
			if (!IsValidVector(first) || !IsValidVector(second)) { continue; }
			Vector2 firstScreen = cam.WorldToScreen(first);
			Vector2 secondScreen = cam.WorldToScreen(second);
			if (ScreenSegmentVisible(viewport, firstScreen, secondScreen))
			{
				GUI.DrawLine(spriteBatch, firstScreen, secondScreen, color, 0f, thickness);
			}
		}
	}

	private static void DrawWorldCircle(
		SpriteBatch spriteBatch,
		Camera cam,
		Vector2 center,
		float radius,
		Color color,
		float thickness,
		Rectangle viewport)
	{
		if (spriteBatch == null || cam == null || !IsValidVector(center) ||
			float.IsNaN(radius) || float.IsInfinity(radius) || radius <= 0f)
		{
			return;
		}
		const int segments = 64;
		Vector2 previousWorld = center + new Vector2(radius, 0f);
		for (int i = 1; i <= segments; i++)
		{
			float angle = MathHelper.TwoPi * i / segments;
			Vector2 currentWorld = center + new Vector2(
				(float)Math.Cos(angle) * radius,
				(float)Math.Sin(angle) * radius);
			Vector2 previousScreen = cam.WorldToScreen(previousWorld);
			Vector2 currentScreen = cam.WorldToScreen(currentWorld);
			if (ScreenSegmentVisible(viewport, previousScreen, currentScreen))
			{
				GUI.DrawLine(spriteBatch, previousScreen, currentScreen, color, 0f, thickness);
			}
			previousWorld = currentWorld;
		}
	}

	private static void DrawWorldPointBox(
		SpriteBatch spriteBatch,
		Camera cam,
		Vector2 worldPosition,
		float worldSize,
		Color color,
		float thickness)
	{
		if (!TryGetWorldScreenRect(cam, worldPosition, new Vector2(worldSize, worldSize), out Rectangle rect))
		{
			return;
		}
		GUI.DrawRectangle(spriteBatch, rect, color, isFilled: false, thickness: thickness);
	}

	private static void DrawMiningPerchMarkers(SpriteBatch spriteBatch, Camera cam)
	{
		if (spriteBatch == null || cam == null) { return; }

		// Draw the throttled current samples first so the committed magenta
		// perch marker remains visible on top of a coincident sample dot.
		foreach (var marker in AIObjectiveMineNearbyOre.GetActiveMiningCurrentSampleDebugMarkers())
		{
			if (marker.Character == null || marker.Character.Removed) { continue; }
			DrawMiningCurrentSampleDot(spriteBatch, cam, marker);
		}

		foreach (var marker in AIObjectiveMineNearbyOre.GetActiveMiningPerchDebugMarkers())
		{
			if (marker.Character == null || marker.Character.Removed) { continue; }
			DrawPerchStyleWorldMarker(spriteBatch, cam, marker.Position, marker.Size);
		}
	}

	private static void DrawCombatOrderRangeCircles(SpriteBatch spriteBatch, Camera cam)
	{
		if (spriteBatch == null || cam == null) { return; }

		Rectangle viewport = GetExpandedViewport(spriteBatch, 160);
		// Match EVASIVE_MANEUVERS' blue detection-range circle. Unlike the fixed
		// firearm range below, this is the active order's configured search radius.
		Color seekingRangeColor = new Color(80, 175, 255, 150);
		// Match EVASIVE_MANEUVERS' yellow weapon-range circle. The engagement
		// radius is HUNT's fixed visible-fire distance, not its pursuit radius.
		Color engagementRangeColor = new Color(255, 205, 70, 185);
		foreach (Character bot in Character.CharacterList)
		{
			if (bot == null || bot.Removed || bot.IsDead || bot.AIController == null ||
				!TryGetActiveCombatOrderSeekingRadius(bot, out float seekingRadius))
			{
				continue;
			}

			if (seekingRadius > 0f)
			{
				DrawWorldCircle(
					spriteBatch,
					cam,
					bot.WorldPosition,
					seekingRadius,
					seekingRangeColor,
					1.5f,
					viewport);
			}

			DrawWorldCircle(
				spriteBatch,
				cam,
				bot.WorldPosition,
				AIObjectiveHunt.FireRange,
				engagementRangeColor,
				1.5f,
				viewport);
		}
	}

	private static bool TryGetActiveCombatOrderSeekingRadius(Character bot, out float seekingRadius)
	{
		seekingRadius = 0f;
		if (bot?.CurrentOrders == null) { return false; }
		foreach (Order order in bot.CurrentOrders)
		{
			if (order == null) { continue; }
			Identifier identifier = order.Identifier;
			if (identifier == HuntOrderIdentifier)
			{
				seekingRadius = AIObjectiveHunt.DefaultSearchRadius;
				if (!order.Option.IsEmpty)
				{
					// GUARD is encoded as HUNT with guard:<target id>:<radius>.
					string radiusText = order.Option.Value;
					int lastSeparator = radiusText.LastIndexOf(':');
					if (lastSeparator >= 0)
					{
						radiusText = radiusText.Substring(lastSeparator + 1);
					}
					if (float.TryParse(radiusText, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedRadius) &&
						float.IsFinite(parsedRadius) && parsedRadius >= 0f)
					{
						seekingRadius = parsedRadius;
					}
				}
				return true;
			}
			if (identifier == HoldPositionOrderIdentifier)
			{
				if (!order.Option.IsEmpty &&
					float.TryParse(order.Option.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedRadius) &&
					float.IsFinite(parsedRadius) && parsedRadius >= 0f)
				{
					seekingRadius = parsedRadius;
				}
				return true;
			}
		}
		return false;
	}

	private static void DrawMiningCurrentSampleDot(
		SpriteBatch spriteBatch,
		Camera cam,
		AIObjectiveMineNearbyOre.MiningCurrentSampleDebugMarker marker)
	{
		Vector2 screen = cam.WorldToScreen(marker.Position);
		if (!ScreenPointVisible(GetExpandedViewport(spriteBatch, 12), screen)) { return; }

		// Accepted samples all share a fixed raw-current scale supplied by the
		// objective. A dot's color therefore remains stable when the bot turns.
		float rawCurrentRatio = marker.RawCurrentColorScale > 0.0001f
			? MathHelper.Clamp(marker.CurrentSpeed / marker.RawCurrentColorScale, 0f, 1f)
			: 0f;
		Color rawCurrentColor = Color.Lerp(
			new Color(45, 255, 90, 245),
			new Color(255, 65, 45, 245),
			rawCurrentRatio);

		Color color;
		switch (marker.Result)
		{
			case AIObjectiveMineNearbyOre.MiningCurrentSampleResult.TargetClearanceRejected:
				color = new Color(95, 95, 105, 230);
				break;
			case AIObjectiveMineNearbyOre.MiningCurrentSampleResult.TerrainOrHullRejected:
				color = new Color(145, 145, 155, 235);
				break;
			case AIObjectiveMineNearbyOre.MiningCurrentSampleResult.RouteRejected:
				color = new Color(255, 150, 35, 245);
				break;
			case AIObjectiveMineNearbyOre.MiningCurrentSampleResult.RayRejected:
				color = new Color(255, 55, 55, 245);
				break;
			case AIObjectiveMineNearbyOre.MiningCurrentSampleResult.Selected:
				color = rawCurrentColor;
				break;
			default:
				color = rawCurrentColor;
				break;
		}

		int radius = marker.Result == AIObjectiveMineNearbyOre.MiningCurrentSampleResult.Selected ? 4 : 2;
		Rectangle rect = new Rectangle(
			(int)Math.Round(screen.X) - radius,
			(int)Math.Round(screen.Y) - radius,
			radius * 2 + 1,
			radius * 2 + 1);
		GUI.DrawRectangle(spriteBatch, rect, color, isFilled: true);
		if (marker.Result == AIObjectiveMineNearbyOre.MiningCurrentSampleResult.Selected)
		{
			Rectangle outline = rect;
			outline.Inflate(2, 2);
			GUI.DrawRectangle(spriteBatch, outline, Color.White, isFilled: false, thickness: 1f);
		}
	}

	private static void DrawPerchStyleWorldMarker(
		SpriteBatch spriteBatch,
		Camera cam,
		Vector2 worldPosition,
		float worldSize)
	{
		DrawPerchStyleWorldMarker(
			spriteBatch,
			cam,
			worldPosition,
			worldSize,
			new Color(255, 80, 220, 255));
	}

	private static void DrawPerchStyleWorldMarker(
		SpriteBatch spriteBatch,
		Camera cam,
		Vector2 worldPosition,
		float worldSize,
		Color color)
	{
		if (!TryGetWorldScreenRect(cam, worldPosition, worldSize, out Rectangle rect)) { return; }

		GUI.DrawRectangle(spriteBatch, rect, color, isFilled: false, thickness: 2.0f);

		Rectangle outer = rect;
		outer.Inflate(3, 3);
		GUI.DrawRectangle(spriteBatch, outer, color * 0.75f, isFilled: false, thickness: 1.0f);
	}

	private static void LogHelmCollisionMarker(AIObjectiveHelm.HelmCollisionDebugMarker marker)
	{
		if (marker == null || (!marker.AnyLimited && !marker.HasRejectedRouteSegment) ||
			marker.Sequence == lastLoggedHelmCollisionSequence ||
			Timing.TotalTime < nextHelmCollisionLogTime)
		{
			return;
		}
		lastLoggedHelmCollisionSequence = marker.Sequence;
		nextHelmCollisionLogTime = Timing.TotalTime + 1.0;
		LuaCsLogger.LogMessage("[AI_NPC HELM/C#/COLLISION] " + marker.Describe());
	}

	private static void DrawHelmCollisionMarker(
		SpriteBatch spriteBatch,
		Camera cam,
		AIObjectiveHelm.HelmCollisionDebugMarker marker)
	{
		if (spriteBatch == null || cam == null || marker == null) { return; }
		Rectangle expandedViewport = GetExpandedViewport(spriteBatch, 160);

		Color envelopeColor = new Color(30, 255, 90, 255);
		Color targetEnvelopeColor = new Color(60, 235, 255, 255);
		Color stagingPointColor = new Color(255, 80, 220, 255);
		Color finalPointColor = new Color(255, 220, 40, 255);
		Color clearColor = new Color(30, 255, 90, 255);
		Color limitedColor = new Color(255, 220, 40, 255);
		Color emergencyColor = new Color(255, 55, 55, 255);
		Color predictiveEdgeColor = new Color(60, 235, 255, 255);
		Color corridorColor = new Color(60, 235, 255, 255);
		Color routeColor = new Color(70, 145, 255, 255);
		Color currentRouteColor = Color.White;
		Color rejectedRouteColor = new Color(255, 60, 220, 255);
		Color rejectedSegmentColor = new Color(255, 55, 55, 255);
		Color terrainBackboneColor = new Color(100, 165, 220, 150);
		Color terrainHitColor = new Color(255, 155, 45, 220);
		Color terrainNormalColor = new Color(60, 235, 255, 210);
		Color connectorInputColor = new Color(255, 235, 70, 255);
		Color committedTerrainColor = new Color(40, 255, 105, 255);
		Color firstFailureEllipseColor = new Color(60, 235, 255, 255);
		Color secondFailureEllipseColor = new Color(255, 220, 40, 255);
		Color componentRepairColor = new Color(40, 255, 105, 255);
		Color iceSpireDetourColor = new Color(60, 235, 255, 220);
		Color iceSpireDetourActiveColor = Color.White;
		Color iceSpireDetourCenterColor = new Color(255, 155, 45, 255);
		Color iceSpireNearbyTerrainNormalColor = new Color(150, 255, 120, 210);
		Color destructibleRejectedColor = new Color(255, 80, 220, 255);
		Color icePatchParentColor = new Color(120, 150, 185, 130);
		Color icePatchPlannedColor = new Color(255, 220, 40, 230);
		Color icePatchActiveColor = new Color(60, 235, 255, 255);
		Color icePatchCommittedColor = new Color(40, 255, 105, 255);
		Color icePatchStaleColor = new Color(255, 155, 45, 255);
		Color icePatchPredictedColor = new Color(255, 80, 220, 230);

		if (TryGetWorldScreenRect(cam, marker.EnvelopeMinimumWorld, marker.EnvelopeMaximumWorld, out Rectangle envelopeRect))
		{
			GUI.DrawRectangle(spriteBatch, envelopeRect, envelopeColor * 0.08f, isFilled: true);
			GUI.DrawRectangle(spriteBatch, envelopeRect, envelopeColor, isFilled: false, thickness: 3.0f);
		}
		if (marker.HasTargetEnvelope &&
			TryGetWorldScreenRect(
				cam,
				marker.TargetEnvelopeMinimumWorld,
				marker.TargetEnvelopeMaximumWorld,
				out Rectangle targetEnvelopeRect))
		{
			// Same rectangle treatment as the controlled submarine, with a distinct
			// color so overlapping moving-submarine envelopes remain readable.
			GUI.DrawRectangle(
				spriteBatch,
				targetEnvelopeRect,
				targetEnvelopeColor * 0.08f,
				isFilled: true);
			GUI.DrawRectangle(
				spriteBatch,
				targetEnvelopeRect,
				targetEnvelopeColor,
				isFilled: false,
				thickness: 3.0f);
		}
		Rectangle corridorRect = Rectangle.Empty;
		if (marker.HasDockingCorridor &&
			TryGetWorldScreenRect(cam, marker.DockingCorridorMinimumWorld, marker.DockingCorridorMaximumWorld, out corridorRect))
		{
			GUI.DrawRectangle(spriteBatch, corridorRect, corridorColor * 0.12f, isFilled: true);
			GUI.DrawRectangle(spriteBatch, corridorRect, corridorColor, isFilled: false, thickness: 2.0f);
		}
		if (marker.HasStagingPoint)
		{
			// Keep docking's existing perch-style staging marker and reuse it for
			// point-navigation's physics-derived braking/staging root.
			DrawPerchStyleWorldMarker(
				spriteBatch,
				cam,
				marker.StagingPointWorld,
				70.0f,
				stagingPointColor);
		}
		if (marker.HasFinalPoint)
		{
			// Same double-rectangle marker, slightly larger and with a distinct color,
			// at the actual terminal docking/navigation root.
			DrawPerchStyleWorldMarker(
				spriteBatch,
				cam,
				marker.FinalPointWorld,
				95.0f,
				finalPointColor);
		}

		int backboneStride = Math.Max(
			1,
			(int)Math.Ceiling(
				marker.TerrainBackboneWorld.Length / (double)HelmDebugMaximumRouteSegments));
		for (int i = backboneStride; i < marker.TerrainBackboneWorld.Length; i += backboneStride)
		{
			int previousIndex = Math.Max(0, i - backboneStride);
			Vector2 startScreen = cam.WorldToScreen(marker.TerrainBackboneWorld[previousIndex]);
			Vector2 endScreen = cam.WorldToScreen(marker.TerrainBackboneWorld[i]);
			if (!ScreenSegmentVisible(expandedViewport, startScreen, endScreen)) { continue; }
			GUI.DrawLine(
				spriteBatch,
				startScreen,
				endScreen,
				terrainBackboneColor,
				0.0f,
				1.5f);
		}
		DrawTerrainDebugPoints(spriteBatch, cam, marker.TerrainHitWorld, terrainHitColor, 3);
		DrawTerrainDebugPoints(spriteBatch, cam, marker.TerrainRejectedWorld, rejectedRouteColor, 5);
		DrawTerrainDebugPoints(
			spriteBatch,
			cam,
			marker.TerrainConnectorInputWorld,
			connectorInputColor,
			6,
			renderAll: true);
		int terrainNormalCount = Math.Min(
			marker.TerrainNormalStartWorld.Length,
			marker.TerrainNormalEndWorld.Length);
		int terrainNormalStride = Math.Max(
			1,
			(int)Math.Ceiling(
				terrainNormalCount / (double)HelmDebugMaximumPointsPerCollection));
		for (int i = 0; i < terrainNormalCount; i += terrainNormalStride)
		{
			Vector2 startScreen = cam.WorldToScreen(marker.TerrainNormalStartWorld[i]);
			Vector2 endScreen = cam.WorldToScreen(marker.TerrainNormalEndWorld[i]);
			if (!ScreenSegmentVisible(expandedViewport, startScreen, endScreen)) { continue; }
			GUI.DrawLine(
				spriteBatch,
				startScreen,
				endScreen,
				terrainNormalColor,
				0.0f,
				1.5f);
		}

		Vector2 candidatePreviousWorld =
			(marker.EnvelopeMinimumWorld + marker.EnvelopeMaximumWorld) * 0.5f;
		int candidateStride = Math.Max(
			1,
			(int)Math.Ceiling(
				marker.TerrainCandidateWorld.Length / (double)HelmDebugMaximumRouteSegments));
		for (int i = 0; i < marker.TerrainCandidateWorld.Length; i += candidateStride)
		{
			Vector2 candidateWorld = marker.TerrainCandidateWorld[i];
			Vector2 startScreen = cam.WorldToScreen(candidatePreviousWorld);
			Vector2 endScreen = cam.WorldToScreen(candidateWorld);
			if (ScreenSegmentVisible(expandedViewport, startScreen, endScreen))
			{
				GUI.DrawLine(
					spriteBatch,
					startScreen,
					endScreen,
					routeColor * 0.65f,
					0.0f,
					1.5f);
			}
			candidatePreviousWorld = candidateWorld;
		}
		if (marker.TerrainRefinementActive)
		{
			DrawWorldPolylineBudgeted(
				spriteBatch,
				cam,
				marker.TerrainRefinementAffectedWorld,
				rejectedSegmentColor,
				3.0f,
				expandedViewport);
			DrawTerrainDebugPoints(
				spriteBatch,
				cam,
				marker.TerrainRefinementAffectedWorld,
				rejectedSegmentColor,
				8);
		}
		DrawWorldPolylineBudgeted(
			spriteBatch,
			cam,
			marker.TerrainFailureEllipseFirstWorld,
			firstFailureEllipseColor,
			2.5f,
			expandedViewport);
		DrawWorldPolylineBudgeted(
			spriteBatch,
			cam,
			marker.TerrainFailureEllipseSecondWorld,
			secondFailureEllipseColor,
			2.5f,
			expandedViewport);
		DrawWorldSegmentPairsBudgeted(
			spriteBatch,
			cam,
			marker.TerrainComponentRepairWorld,
			componentRepairColor,
			4.0f,
			expandedViewport);

		// Ice-spire detours use the same world-to-screen primitives as RouteWorld.
		// Non-active detours are viewport-culled and all large point collections are
		// budgeted; active/replayed detours remain visible for diagnosis.
		if (marker.IceSpireDetours != null)
		{
			foreach (var detour in marker.IceSpireDetours)
			{
				if (detour == null) { continue; }
				if (!detour.Active && !detour.ReplayActive && IsValidVector(detour.CenterWorld))
				{
					Vector2 centerScreen = cam.WorldToScreen(detour.CenterWorld);
					if (!ScreenPointVisible(expandedViewport, centerScreen)) { continue; }
				}

				Color detourBaseColor = detour.ReplayActive
					? routeColor
					: detour.Active
						? iceSpireDetourActiveColor
						: detour.Accepted
							? iceSpireDetourColor
							: destructibleRejectedColor;

				int nearbyTerrainNormalCount = Math.Min(
					detour.NearbyTerrainNormalStartWorld?.Length ?? 0,
					detour.NearbyTerrainNormalEndWorld?.Length ?? 0);
				int nearbyTerrainNormalStride = Math.Max(
					1,
					(int)Math.Ceiling(nearbyTerrainNormalCount / 96.0));
				for (int i = 0; i < nearbyTerrainNormalCount; i += nearbyTerrainNormalStride)
				{
					Vector2 normalStart = detour.NearbyTerrainNormalStartWorld[i];
					Vector2 normalEnd = detour.NearbyTerrainNormalEndWorld[i];
					if (!IsValidVector(normalStart) || !IsValidVector(normalEnd)) { continue; }
					Vector2 normalStartScreen = cam.WorldToScreen(normalStart);
					Vector2 normalEndScreen = cam.WorldToScreen(normalEnd);
					if (!ScreenSegmentVisible(expandedViewport, normalStartScreen, normalEndScreen)) { continue; }
					GUI.DrawLine(
						spriteBatch,
						normalStartScreen,
						normalEndScreen,
						iceSpireNearbyTerrainNormalColor,
						0.0f,
						detour.Active ? 2.5f : 1.5f);
				}

				int detourNormalCount = Math.Min(
					detour.NormalStartWorld?.Length ?? 0,
					detour.NormalEndWorld?.Length ?? 0);
				int detourNormalStride = Math.Max(1, (int)Math.Ceiling(detourNormalCount / 96.0));
				for (int i = 0; i < detourNormalCount; i += detourNormalStride)
				{
					Vector2 normalStart = detour.NormalStartWorld[i];
					Vector2 normalEnd = detour.NormalEndWorld[i];
					if (!IsValidVector(normalStart) || !IsValidVector(normalEnd)) { continue; }
					Vector2 normalStartScreen = cam.WorldToScreen(normalStart);
					Vector2 normalEndScreen = cam.WorldToScreen(normalEnd);
					if (!ScreenSegmentVisible(expandedViewport, normalStartScreen, normalEndScreen)) { continue; }
					GUI.DrawLine(
						spriteBatch,
						normalStartScreen,
						normalEndScreen,
						detour.Active ? terrainNormalColor : terrainNormalColor * 0.65f,
						0.0f,
						detour.Active ? 2.5f : 1.5f);
				}

				Vector2[] detourWaypoints = detour.ReplayActive
					? (detour.ReplayWaypointsWorld ?? Array.Empty<Vector2>())
					: (detour.WaypointsWorld ?? Array.Empty<Vector2>());
				int detourWaypointStride = Math.Max(
					1,
					(int)Math.Ceiling(
						detourWaypoints.Length / (double)HelmDebugMaximumPointsPerCollection));
				for (int i = 0; i < detourWaypoints.Length; i += detourWaypointStride)
				{
					Vector2 waypointWorld = detourWaypoints[i];
					if (!IsValidVector(waypointWorld)) { continue; }
					bool currentDetourWaypoint = !detour.ReplayActive && detour.Active && i == detour.CurrentWaypointIndex;
					Color waypointColor = currentDetourWaypoint
						? currentRouteColor
						: detourBaseColor;

					int previousDetourIndex = Math.Max(0, i - detourWaypointStride);
					if (i > 0 && IsValidVector(detourWaypoints[previousDetourIndex]))
					{
						Vector2 detourStartScreen = cam.WorldToScreen(detourWaypoints[previousDetourIndex]);
						Vector2 detourEndScreen = cam.WorldToScreen(waypointWorld);
						if (ScreenSegmentVisible(expandedViewport, detourStartScreen, detourEndScreen))
						{
							GUI.DrawLine(
								spriteBatch,
								detourStartScreen,
								detourEndScreen,
								waypointColor,
								0.0f,
								currentDetourWaypoint ? 4.0f : detour.Active ? 3.0f : 2.0f);
						}
					}

					if (ScreenPointVisible(expandedViewport, cam.WorldToScreen(waypointWorld)) &&
						TryGetWorldScreenRect(cam, waypointWorld, new Vector2(24f, 24f), out Rectangle detourWaypointRect))
					{
						GUI.DrawRectangle(
							spriteBatch,
							detourWaypointRect,
							waypointColor,
							isFilled: false,
							thickness: currentDetourWaypoint ? 3.0f : 2.0f);
					}
				}

				if (detour.ReplayActive)
				{
					DrawTerrainDebugPoints(
						spriteBatch,
						cam,
						detour.ReplayRejectedWorld,
						rejectedRouteColor,
						6,
						renderAll: true);
					DrawTerrainDebugPoints(
						spriteBatch,
						cam,
						detour.ReplayAffectedWorld,
						rejectedSegmentColor,
						9,
						renderAll: true);
					if (IsValidVector(detour.CenterWorld))
					{
						Vector2 replayTextPosition =
							cam.WorldToScreen(detour.CenterWorld) + new Vector2(18f, 92f);
						string replayText =
							$"SPIRE REFINEMENT {detour.ReplayFrameIndex + 1}/{detour.ReplayFrameCount}\n" +
							TrimConsoleLine(detour.ReplayAction);
						GUI.DrawString(
							spriteBatch,
							replayTextPosition + Vector2.One,
							replayText,
							Color.Black * 0.95f,
							font: GUIStyle.SmallFont);
						GUI.DrawString(
							spriteBatch,
							replayTextPosition,
							replayText,
							Color.White,
							font: GUIStyle.SmallFont);
					}
				}

				if (IsValidVector(detour.CenterWorld) &&
					TryGetWorldScreenRect(cam, detour.CenterWorld, new Vector2(34f, 34f), out Rectangle detourCenterRect))
				{
					GUI.DrawRectangle(
						spriteBatch,
						detourCenterRect,
						detour.Accepted ? iceSpireDetourCenterColor : destructibleRejectedColor,
						isFilled: false,
						thickness: detour.Active ? 3.0f : 1.5f);
				}
			}
		}

		int replayWallId = 0;
		if (marker.IceSpireDetours != null)
		{
			foreach (var detour in marker.IceSpireDetours)
			{
				if (detour?.ReplayActive == true) { replayWallId = detour.WallId; break; }
			}
		}
		if (marker.Destructibles != null)
		{
			foreach (var destructible in marker.Destructibles)
			{
				if (destructible == null || !IsValidVector(destructible.CenterWorld) ||
					(destructible.WallId != marker.ActiveIceSpireDetourWallId &&
					 destructible.WallId != replayWallId))
				{
					continue;
				}
				Vector2 centerScreen = cam.WorldToScreen(destructible.CenterWorld);
				if (!ScreenPointVisible(expandedViewport, centerScreen)) { continue; }
				Vector2 textPosition = centerScreen + new Vector2(18f, -18f);
				string rejectionText =
					$"{destructible.RejectedNotSolid}/" +
					$"{destructible.RejectedOutside}/" +
					$"{destructible.RejectedAdjacentSolid}/" +
					$"{destructible.RejectedDegenerate}/" +
					$"{destructible.RejectedInvalidNormal}";
				string statusLine = !destructible.DetourAccepted &&
					!string.IsNullOrWhiteSpace(destructible.Status)
					? "\nstatus=" + TrimConsoleLine(destructible.Status)
					: string.Empty;
				string destructibleLabel =
					$"{destructible.TypeName} #{destructible.WallId}\n" +
					$"cells={destructible.CellCount} fx={destructible.FixtureCount} " +
					$"spireN={destructible.SpireNormalCount} terrainN={destructible.NearbyTerrainNormalCount} " +
					$"route={destructible.DetourWaypointCount} " +
					$"snapshot={(destructible.InObstacleSnapshot ? "Y" : "N")} " +
					$"accepted={(destructible.DetourAccepted ? "Y" : "N")}\n" +
					$"edgeReject={rejectionText}" + statusLine;
				Color destructibleTextColor = destructible.DetourAccepted
					? (destructible.InObstacleSnapshot ? iceSpireDetourCenterColor : Color.White)
					: destructibleRejectedColor;
				GUI.DrawString(
					spriteBatch,
					textPosition + Vector2.One,
					destructibleLabel,
					Color.Black * 0.95f,
					font: GUIStyle.SmallFont);
				GUI.DrawString(
					spriteBatch,
					textPosition,
					destructibleLabel,
					destructibleTextColor,
					font: GUIStyle.SmallFont);
			}
		}

		Vector2 routePreviousWorld = (marker.EnvelopeMinimumWorld + marker.EnvelopeMaximumWorld) * 0.5f;
		int routeStride = Math.Max(
			1,
			(int)Math.Ceiling(marker.RouteWorld.Length / (double)HelmDebugMaximumRouteSegments));
		for (int i = 0; i < marker.RouteWorld.Length; i += routeStride)
		{
			Vector2 routeWorld = marker.RouteWorld[i];
			Color baseRouteColor = marker.TerrainRefinementActive
				? routeColor
				: marker.TerrainCandidateWorld.Length > 0
				? committedTerrainColor
				: routeColor;
			Color segmentColor = i == marker.CurrentRouteIndex ? currentRouteColor : baseRouteColor;
			Vector2 startScreen = cam.WorldToScreen(routePreviousWorld);
			Vector2 endScreen = cam.WorldToScreen(routeWorld);
			if (ScreenSegmentVisible(expandedViewport, startScreen, endScreen))
			{
				GUI.DrawLine(
					spriteBatch,
					startScreen,
					endScreen,
					segmentColor,
					0.0f,
					i == marker.CurrentRouteIndex ? 4.0f : 2.0f);
			}
			if (ScreenPointVisible(expandedViewport, endScreen) &&
				TryGetWorldScreenRect(cam, routeWorld, new Vector2(24f, 24f), out Rectangle waypointRect))
			{
				GUI.DrawRectangle(spriteBatch, waypointRect, segmentColor, isFilled: false, thickness: 2.0f);
			}
			routePreviousWorld = routeWorld;
		}
		var icePatch = marker.IceChunkPatch;
		if (icePatch != null)
		{
			DrawWorldPolylineBudgeted(
				spriteBatch,
				cam,
				icePatch.ParentRouteWorld,
				icePatchParentColor,
				1.5f,
				expandedViewport);

			Color patchColor = icePatch.State == "committed"
				? icePatchCommittedColor
				: icePatch.State == "active"
					? icePatchActiveColor
					: icePatch.State == "stalevalid" || icePatch.State == "stale-valid"
						? icePatchStaleColor
						: icePatchPlannedColor;
			DrawWorldPolylineBudgeted(
				spriteBatch,
				cam,
				icePatch.PatchRouteWorld,
				patchColor,
				icePatch.RouteInstalled ? 4.0f : 2.5f,
				expandedViewport);

			if (TryGetWorldScreenRect(
					cam,
					icePatch.PredictedMinimumWorld,
					icePatch.PredictedMaximumWorld,
					out Rectangle predictedChunkRect))
			{
				GUI.DrawRectangle(
					spriteBatch,
					predictedChunkRect,
					icePatchPredictedColor * 0.10f,
					isFilled: true);
				GUI.DrawRectangle(
					spriteBatch,
					predictedChunkRect,
					icePatchPredictedColor,
					isFilled: false,
					thickness: 2.0f);
			}
			if (TryGetWorldScreenRect(
					cam,
					icePatch.AnticipatedMinimumWorld,
					icePatch.AnticipatedMaximumWorld,
					out Rectangle anticipatedChunkRect))
			{
				GUI.DrawRectangle(
					spriteBatch,
					anticipatedChunkRect,
					patchColor,
					isFilled: false,
					thickness: 2.0f);
			}

			if (TryGetWorldScreenRect(
					cam,
					icePatch.EntryWorld,
					new Vector2(28f, 28f),
					out Rectangle iceEntryRect))
			{
				GUI.DrawRectangle(spriteBatch, iceEntryRect, patchColor, isFilled: false, thickness: 3.0f);
			}
			if (TryGetWorldScreenRect(
					cam,
					icePatch.ExitWorld,
					new Vector2(28f, 28f),
					out Rectangle iceExitRect))
			{
				GUI.DrawRectangle(spriteBatch, iceExitRect, patchColor, isFilled: true);
			}

			Vector2 chunkScreen = cam.WorldToScreen(icePatch.CurrentChunkWorld);
			if (ScreenPointVisible(expandedViewport, chunkScreen))
			{
				Rectangle chunkMarker = new Rectangle(
					(int)chunkScreen.X - 7,
					(int)chunkScreen.Y - 7,
					14,
					14);
				GUI.DrawRectangle(spriteBatch, chunkMarker, icePatchPredictedColor, isFilled: false, thickness: 2.0f);
			}

			Vector2 timingLabelPosition = cam.WorldToScreen(icePatch.EntryWorld) + new Vector2(12f, -46f);
			string timingLabel =
				$"ICE PATCH {icePatch.State.ToUpperInvariant()} body={icePatch.BodyId} {icePatch.TimingMode.ToUpperInvariant()}\n" +
				$"entry={icePatch.EntryDistanceWorld:0}W exit={icePatch.ExitDistanceWorld:0}W " +
				$"conflict={icePatch.ConflictStartSeconds:0.0}->{icePatch.ConflictEndSeconds:0.0}s reserve={icePatch.TimeReserveSeconds:0.0}s\n" +
				$"required={icePatch.RequiredTransitSpeed:0.00} cmd={icePatch.CommandedTransitSpeed:0.00} " +
				$"map={icePatch.IndexMapping} refresh={icePatch.RefreshStatus}";
			GUI.DrawString(spriteBatch, timingLabelPosition + Vector2.One, timingLabel, Color.Black * 0.95f, font: GUIStyle.SmallFont);
			GUI.DrawString(spriteBatch, timingLabelPosition, timingLabel, patchColor, font: GUIStyle.SmallFont);
		}

		if (marker.HasRejectedRouteSegment)
		{
			GUI.DrawLine(
				spriteBatch,
				cam.WorldToScreen(marker.RejectedRouteStartWorld),
				cam.WorldToScreen(marker.RejectedRouteEndWorld),
				rejectedSegmentColor,
				0.0f,
				5.0f);
		}

		foreach (var ray in marker.Rays)
		{
			if (ray == null) { continue; }
			bool predictiveEdgeRay = ray.Name.StartsWith("PREDICT-", StringComparison.Ordinal);
			Color rayColor = predictiveEdgeRay
				? predictiveEdgeColor
				: ray.Emergency
					? emergencyColor
					: (ray.Limited ? limitedColor : clearColor);
			Vector2 startScreen = cam.WorldToScreen(ray.StartWorld);
			Vector2 endScreen = cam.WorldToScreen(ray.EndWorld);
			if (Vector2.DistanceSquared(startScreen, endScreen) < 16.0f)
			{
				Vector2 tickDirection = new Vector2(ray.Direction.X, -ray.Direction.Y);
				if (tickDirection.LengthSquared() > 0.0001f) { tickDirection.Normalize(); }
				endScreen = startScreen + tickDirection * 18.0f;
			}
			GUI.DrawLine(
				spriteBatch,
				startScreen,
				endScreen,
				rayColor,
				0.0f,
				predictiveEdgeRay ? 3.0f : ray.Emergency ? 4.0f : 2.5f);

			Rectangle hitRect = Rectangle.Empty;
			if (ray.Hit && TryGetWorldScreenRect(cam, ray.HitWorld, new Vector2(30f, 30f), out hitRect))
			{
				GUI.DrawRectangle(spriteBatch, hitRect, rayColor, isFilled: false, thickness: 2.0f);
			}
		}

		Vector2 labelWorld = new Vector2(marker.EnvelopeMinimumWorld.X, marker.EnvelopeMaximumWorld.Y);
		Vector2 labelPosition = cam.WorldToScreen(labelWorld) + new Vector2(10f, 10f);
		if (cachedHelmLabelSequence != marker.Sequence)
		{
			cachedHelmLabelSequence = marker.Sequence;
			cachedHelmLabel =
				$"HELM route+obstacle-aware-MPC #{marker.Sequence} ({marker.Phase}) waypoint {marker.CurrentRouteIndex}/{marker.RouteWorld.Length}\n" +
				$"route: {TrimConsoleLine(marker.RouteStatus)}\n" +
				"alternate renderer: " + AIObjectiveHelm.ImplementationVersion +
				" vanilla Helm skill gain + vanilla-style helm acquisition/recovery + vanilla self-preservation yielding; predictive floating-ice planned/committed local reroute with dynamic route-health ownership + splice-index preservation + timed pass/wait traversal + stale-valid retention + one-envelope trailing-normal stand-off + one-envelope planned repulsion + five-pass strong local Gaussian; selective spire recluster; main representation/graph reused outside spire influence tubes; local main+spire rebuild; main-matched Gaussian spacing; constrained post-nudge smoothing + final spire Gaussian + non-terrain helm full alternate Gaussian; third-forward activation; disturbance-latched shield with clearance handoff; two-pass strong pre-navigation helm Gaussian + preserved helm route + DirectApproach-only simplification + soft helm transit corridor + route-health recovery; no waypoint merging\n" +
				$"ice-spire alternate routes: {marker.IceSpireDetours?.Length ?? 0}; trigger wall: {marker.ActiveIceSpireDetourWallId}\n" +
				$"ice-spire preplan: {TrimConsoleLine(marker.IceSpireDetourStatus)}\n" +
				$"normal-route raw seed offset: {AIObjectiveHelm.TerrainNormalWaypointInitialOffsetDisplay:0.##} world; ice-spire seed offset: {AIObjectiveHelm.MpcIceSpireDetourInitialNormalOffsetDisplay:0.##} world\n" +
				$"neighbor edge-normal nudge bias: {AIObjectiveHelm.TerrainNormalNeighborNudgeBias:0.00}; pair radius: {AIObjectiveHelm.TerrainNormalNeighborPairMaximumDistanceDisplay:0.##} world\n" +
				$"ice-spire nudge backbone bias: {AIObjectiveHelm.MpcIceSpireDetourBackboneNudgeBias:0.00}; intersection subdivision nodes: {AIObjectiveHelm.MpcIceSpireDetourIntersectionSubdivisionNodeCount}\n" +
				$"ice-spire post-path nudge passes: {Math.Clamp(AIObjectiveHelm.MpcIceSpireDetourPostPathNudgePassCount, 0, 4)}\n" +
				$"ice-spire final Gaussian: passes={Math.Clamp(AIObjectiveHelm.MpcIceSpireFinalGaussianPassCount, 0, 6)} radius={Math.Clamp(AIObjectiveHelm.MpcIceSpireFinalGaussianRadius, 1, 4)} sigma={AIObjectiveHelm.MpcIceSpireFinalGaussianSigma:0.00} blend={AIObjectiveHelm.MpcIceSpireFinalGaussianBlend:0.00}\n" +
				$"route generation budget: {Math.Clamp(AIObjectiveHelm.TerrainRouteGenerationWaypointBudgetPerFrame, 1, 500)} waypoint ops/frame; helm Gaussian shares this budget; terrain strategic replan=last-resort\n" +
				$"helm Gaussian kernel: mainPre={AIObjectiveHelm.HelmRoutePreNavigationGaussianEnabled} alternateFinal={AIObjectiveHelm.HelmRouteAlternateFinalGaussianEnabled} passes={Math.Clamp(AIObjectiveHelm.HelmRoutePreNavigationGaussianPassCount, 0, 4)} radius={Math.Clamp(AIObjectiveHelm.HelmRoutePreNavigationGaussianRadius, 1, 6)} sigma={AIObjectiveHelm.HelmRoutePreNavigationGaussianSigma:0.00} blend={AIObjectiveHelm.HelmRoutePreNavigationGaussianBlend:0.00} maxNeighbor={AIObjectiveHelm.HelmRoutePreNavigationGaussianMaximumNeighborFraction:0.00}\n" +
				$"helm route collapser: disabled; DirectApproach LOS promotion retained; corridorW={AIObjectiveHelm.HelmTransitCorridorPositionWeight:0.###e+0}/{AIObjectiveHelm.HelmTransitCorridorVelocityWeight:0.###e+0}\n" +
				$"helm route recovery: blocked={AIObjectiveHelm.HelmRouteBlockedConnectorConfirmSeconds:0.00}s infeasible={AIObjectiveHelm.HelmMpcInfeasibleConfirmSeconds:0.00}s shieldNoRecoverable={AIObjectiveHelm.MpcDisturbanceShieldNoRecoverableClearanceRecoverySeconds:0.00}s\n" +
				$"ice-chunk predictive reroute: enabled={AIObjectiveHelm.IceChunkPredictiveLocalRerouteEnabled} rebuild={AIObjectiveHelm.IceChunkRouteRebuildIntervalSeconds:0.00}s horizon={AIObjectiveHelm.IceChunkRoutePredictionHorizonSeconds:0.0}s localWindow={AIObjectiveHelm.IceChunkLocalRouteWindowEnvelopeFactor:0.00}env lead={AIObjectiveHelm.IceChunkRouteIntersectionLeadEnvelopeFactor:0.00}env envelopePadding={AIObjectiveHelm.IceChunkEnvelopeAdditionalClearanceDisplay:0}W plannedRepulsion={AIObjectiveHelm.IceChunkPlannedRepulsionEnvelopeFactor:0.00}env freeze={AIObjectiveHelm.IceChunkRouteFreezeRepulsorRangeDisplay:0}W localGaussian={Math.Clamp(AIObjectiveHelm.IceChunkLocalGaussianPassCount, 1, 5)}x(nodes={Math.Clamp(AIObjectiveHelm.IceChunkLocalGaussianTransitionWaypointCount, 1, 8)}+{Math.Clamp(AIObjectiveHelm.IceChunkLocalGaussianTransitionWaypointCount, 1, 8)},r={AIObjectiveHelm.IceChunkLocalGaussianRadius},sigma={AIObjectiveHelm.IceChunkLocalGaussianSigma:0.00},blend={AIObjectiveHelm.IceChunkLocalGaussianBlend:0.00})\n" +
				$"ice-chunk ownership/timing: activate={AIObjectiveHelm.IceChunkPatchActivationEnvelopeFactor:0.00}env or {AIObjectiveHelm.IceChunkPatchActivationTimeSeconds:0.0}s stale={AIObjectiveHelm.IceChunkLastValidPatchSeconds:0.0}s/{AIObjectiveHelm.IceChunkLastValidPatchDisplacementEnvelopeFactor:0.00}env reserve={AIObjectiveHelm.IceChunkTraversalTimeReserveSeconds:0.0}s fallback=rerouter passTarget=learned-kinematics\n" +
				$"Steering authority. Horizontal: {marker.SteeringAuthority.X:0.00}; Vertical: {marker.SteeringAuthority.Y:0.00}\n" +
				$"shield supervisor: {TrimConsoleLine(marker.Mpc?.SafetyStatus ?? "n/a")}\n" +
				"Obstacle-aware MPC and its safety shield are active; the legacy ray curtain is disabled and retained only for reuse.";
			if (!ShowExtendedHelmTelemetry)
			{
				cachedHelmLabel =
					$"HELM route+obstacle-aware-MPC #{marker.Sequence} ({marker.Phase}) waypoint {marker.CurrentRouteIndex}/{marker.RouteWorld.Length}\n" +
					$"Helm input. Horizontal: {marker.SteeringAuthority.X:0.00}; Vertical: {marker.SteeringAuthority.Y:0.00}";
			}
			cachedHelmLabelHeight = GUIStyle.SmallFont.MeasureString(cachedHelmLabel).Y;
		}
		string label = cachedHelmLabel;
		GUI.DrawString(spriteBatch, labelPosition + Vector2.One, label, Color.Black * 0.9f, font: GUIStyle.SmallFont);
		GUI.DrawString(spriteBatch, labelPosition, label, Color.White, font: GUIStyle.SmallFont);
		if (ShowExtendedHelmTelemetry &&
			marker.TerrainRefinementActive &&
			!string.IsNullOrWhiteSpace(marker.TerrainRefinementAction))
		{
			Vector2 reasonPosition = labelPosition + new Vector2(
				0f,
				cachedHelmLabelHeight + 2f);
			string reason = "REFINEMENT ACTION: " + TrimConsoleLine(marker.TerrainRefinementAction);
			GUI.DrawString(
				spriteBatch,
				reasonPosition + Vector2.One,
				reason,
				Color.Black * 0.95f,
				font: GUIStyle.SmallFont);
			GUI.DrawString(
				spriteBatch,
				reasonPosition,
				reason,
				new Color(255, 55, 55, 255),
				font: GUIStyle.SmallFont);
		}
	}

	private static void DrawWorldPolylineBudgeted(
		SpriteBatch spriteBatch,
		Camera cam,
		Vector2[] worldPoints,
		Color color,
		float thickness,
		Rectangle viewport)
	{
		if (spriteBatch == null || cam == null || worldPoints == null ||
			worldPoints.Length < 2)
		{
			return;
		}
		int stride = Math.Max(
			1,
			(int)Math.Ceiling(
				worldPoints.Length / (double)HelmDebugMaximumRouteSegments));
		for (int index = stride; index < worldPoints.Length; index += stride)
		{
			int previousIndex = Math.Max(0, index - stride);
			if (!IsValidVector(worldPoints[previousIndex]) ||
				!IsValidVector(worldPoints[index]))
			{
				continue;
			}
			Vector2 start = cam.WorldToScreen(worldPoints[previousIndex]);
			Vector2 end = cam.WorldToScreen(worldPoints[index]);
			if (!ScreenSegmentVisible(viewport, start, end)) { continue; }
			GUI.DrawLine(spriteBatch, start, end, color, 0.0f, thickness);
		}
	}

	private static void DrawWorldSegmentPairsBudgeted(
		SpriteBatch spriteBatch,
		Camera cam,
		Vector2[] worldPoints,
		Color color,
		float thickness,
		Rectangle viewport)
	{
		if (spriteBatch == null || cam == null || worldPoints == null ||
			worldPoints.Length < 2)
		{
			return;
		}
		int pairCount = worldPoints.Length / 2;
		int pairStride = Math.Max(
			1,
			(int)Math.Ceiling(
				pairCount / (double)HelmDebugMaximumRouteSegments));
		for (int pair = 0; pair < pairCount; pair += pairStride)
		{
			int firstIndex = pair * 2;
			int secondIndex = firstIndex + 1;
			if (!IsValidVector(worldPoints[firstIndex]) ||
				!IsValidVector(worldPoints[secondIndex]))
			{
				continue;
			}
			Vector2 start = cam.WorldToScreen(worldPoints[firstIndex]);
			Vector2 end = cam.WorldToScreen(worldPoints[secondIndex]);
			if (!ScreenSegmentVisible(viewport, start, end)) { continue; }
			GUI.DrawLine(spriteBatch, start, end, color, 0.0f, thickness);
		}
	}

	private static Rectangle GetExpandedViewport(SpriteBatch spriteBatch, int margin = 96)
	{
		if (spriteBatch == null || spriteBatch.GraphicsDevice == null)
		{
			return Rectangle.Empty;
		}
		Rectangle viewport = spriteBatch.GraphicsDevice.Viewport.Bounds;
		if (viewport.Width > 0 && viewport.Height > 0)
		{
			viewport.Inflate(margin, margin);
		}
		return viewport;
	}

	private static bool ScreenPointVisible(Rectangle viewport, Vector2 point)
	{
		return viewport == Rectangle.Empty ||
			viewport.Contains((int)Math.Round(point.X), (int)Math.Round(point.Y));
	}

	private static bool ScreenSegmentVisible(Rectangle viewport, Vector2 start, Vector2 end)
	{
		if (viewport == Rectangle.Empty) { return true; }
		int left = (int)Math.Floor(Math.Min(start.X, end.X));
		int top = (int)Math.Floor(Math.Min(start.Y, end.Y));
		int right = (int)Math.Ceiling(Math.Max(start.X, end.X));
		int bottom = (int)Math.Ceiling(Math.Max(start.Y, end.Y));
		Rectangle bounds = new Rectangle(
			left,
			top,
			Math.Max(1, right - left),
			Math.Max(1, bottom - top));
		return viewport.Intersects(bounds);
	}

	private static void DrawTerrainDebugPoints(
		SpriteBatch spriteBatch,
		Camera cam,
		Vector2[] worldPoints,
		Color color,
		int radius,
		bool renderAll = false)
	{
		if (worldPoints == null || worldPoints.Length == 0) { return; }
		// `renderAll` is retained for call-site compatibility, but the audit found
		// unbounded replay collections to be a major client-side cost. Every
		// collection now has a hard primitive budget and viewport culling.
		int stride = Math.Max(
			1,
			(int)Math.Ceiling(
				worldPoints.Length / (double)HelmDebugMaximumPointsPerCollection));
		Rectangle viewport = GetExpandedViewport(spriteBatch);
		for (int i = 0; i < worldPoints.Length; i += stride)
		{
			if (!IsValidVector(worldPoints[i])) { continue; }
			Vector2 screen = cam.WorldToScreen(worldPoints[i]);
			if (!ScreenPointVisible(viewport, screen)) { continue; }
			Rectangle pointRect = new Rectangle(
				(int)Math.Round(screen.X) - radius,
				(int)Math.Round(screen.Y) - radius,
				radius * 2 + 1,
				radius * 2 + 1);
			GUI.DrawRectangle(spriteBatch, pointRect, color, isFilled: false, thickness: 1.5f);
		}
	}

	private static bool TryGetWorldScreenRect(Camera cam, Vector2 center, float size, out Rectangle screenRect)
	{
		screenRect = Rectangle.Empty;
		if (cam == null || !IsValidVector(center)) { return false; }

		float width = Math.Max(16.0f, size);
		float height = Math.Max(16.0f, size);
		Vector2 topLeft = cam.WorldToScreen(new Vector2(center.X - width * 0.5f, center.Y + height * 0.5f));
		Vector2 bottomRight = cam.WorldToScreen(new Vector2(center.X + width * 0.5f, center.Y - height * 0.5f));

		int left = (int)Math.Floor(Math.Min(topLeft.X, bottomRight.X));
		int top = (int)Math.Floor(Math.Min(topLeft.Y, bottomRight.Y));
		int right = (int)Math.Ceiling(Math.Max(topLeft.X, bottomRight.X));
		int bottom = (int)Math.Ceiling(Math.Max(topLeft.Y, bottomRight.Y));

		screenRect = new Rectangle(left, top, Math.Max(16, right - left), Math.Max(16, bottom - top));
		return true;
	}

	private static bool TryGetWorldScreenRect(
		Camera cam,
		Vector2 minimumWorld,
		Vector2 maximumWorld,
		out Rectangle screenRect)
	{
		screenRect = Rectangle.Empty;
		if (cam == null || !IsValidVector(minimumWorld) || !IsValidVector(maximumWorld) ||
			minimumWorld.X > maximumWorld.X || minimumWorld.Y > maximumWorld.Y)
		{
			return false;
		}

		Vector2 topLeft = cam.WorldToScreen(new Vector2(minimumWorld.X, maximumWorld.Y));
		Vector2 bottomRight = cam.WorldToScreen(new Vector2(maximumWorld.X, minimumWorld.Y));
		int left = (int)Math.Floor(Math.Min(topLeft.X, bottomRight.X));
		int top = (int)Math.Floor(Math.Min(topLeft.Y, bottomRight.Y));
		int right = (int)Math.Ceiling(Math.Max(topLeft.X, bottomRight.X));
		int bottom = (int)Math.Ceiling(Math.Max(topLeft.Y, bottomRight.Y));
		screenRect = new Rectangle(left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));
		return true;
	}

	private static bool IsValidVector(Vector2 value)
	{
		return !float.IsNaN(value.X) && !float.IsInfinity(value.X) &&
			   !float.IsNaN(value.Y) && !float.IsInfinity(value.Y);
	}

	private static bool IsDebugOrdersEnabled()
	{
		RefreshDebugSettings();
		return cachedDebugOrders;
	}

	private static bool IsDebugCombatOrdersEnabled()
	{
		RefreshDebugSettings();
		return cachedDebugCombatOrders;
	}

	private static bool IsHelmNavigationOverlayEnabled()
	{
		return cachedDebugHelmNavigationOverlay;
	}

	private static bool IsTerrainRouteGenerationThrottleEnabled()
	{
		return cachedDebugTerrainRouteGenerationThrottle;
	}

	private static void RefreshDebugSettings()
	{
		double now = Timing.TotalTime;
		if (now < nextDebugSettingsReadTime) { return; }
		nextDebugSettingsReadTime = now + 1.0;

		cachedDebugOrders = false;
		cachedDebugCombatOrders = false;
		cachedDebugHelmNavigationOverlay = false;
		cachedDebugTerrainRouteGenerationThrottle = false;
		AIObjectiveHelm.HelmDebugOverlayEnabled = false;
		AIObjectiveHelm.HelmDebugSnapshotsEnabled = false;
		try
		{
			if (string.IsNullOrWhiteSpace(ModDir)) { return; }
			string configPath = Path.Combine(ModDir, "config.json");
			if (!File.Exists(configPath)) { return; }
			string configText = File.ReadAllText(configPath);
			cachedDebugOrders = TryReadJsonBool(configText, "DebugOrders");
			cachedDebugCombatOrders = TryReadJsonBool(configText, "DebugCombatOrders");
			// v228 primary key. Preserve an existing v227 config without forcing a
			// regeneration: consult the old docking-named key only when the new key is absent.
			cachedDebugHelmNavigationOverlay =
				JsonHasKey(configText, "DebugHelmNavigationOverlay")
					? TryReadJsonBool(configText, "DebugHelmNavigationOverlay")
					: TryReadJsonBool(configText, "DebugDockCollisionOverlay");
			cachedDebugTerrainRouteGenerationThrottle = TryReadJsonBool(configText, "DebugTerrainRouteGenerationThrottle");
			AIObjectiveHelm.HelmDebugOverlayEnabled =
				cachedDebugHelmNavigationOverlay;
			// Terrain route capture is instance-scoped through
			// AIObjectiveHelm.DebugTerrainRouteGenerationThrottle. Keeping the static
			// switch overlay-only prevents one terrain debug session from making every
			// active Helm objective allocate navigation snapshots.
			AIObjectiveHelm.HelmDebugSnapshotsEnabled =
				cachedDebugHelmNavigationOverlay;
		}
		catch
		{
			cachedDebugOrders = false;
			cachedDebugCombatOrders = false;
			cachedDebugHelmNavigationOverlay = false;
			cachedDebugTerrainRouteGenerationThrottle = false;
			AIObjectiveHelm.HelmDebugOverlayEnabled = false;
			AIObjectiveHelm.HelmDebugSnapshotsEnabled = false;
		}
	}

	private static bool JsonHasKey(string text, string key)
	{
		if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(key)) { return false; }
		return text.IndexOf("\"" + key + "\"", StringComparison.OrdinalIgnoreCase) >= 0;
	}

	private static bool TryReadJsonBool(string text, string key)
	{
		if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(key)) { return false; }
		int keyIndex = text.IndexOf("\"" + key + "\"", StringComparison.OrdinalIgnoreCase);
		if (keyIndex < 0) { return false; }

		int colonIndex = text.IndexOf(':', keyIndex);
		if (colonIndex < 0) { return false; }

		int valueIndex = colonIndex + 1;
		while (valueIndex < text.Length && char.IsWhiteSpace(text[valueIndex]))
		{
			valueIndex++;
		}
		return valueIndex < text.Length && text.Substring(valueIndex).StartsWith("true", StringComparison.OrdinalIgnoreCase);
	}
}
