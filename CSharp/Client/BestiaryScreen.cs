using AI_NPCs.Shared.Bestiary;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AI_NPCs.Client;

public static class BestiaryScreen
{
    private const int GuiUpdateOrder = 1000;
    private static GUIFrame? root;
    private static GUIListBox? cardList;
    private static GUIListBox? detailList;
    private static GUITextBox? searchBox;
    private static GUITextBox? descriptionBox;
    private static GUITextBox? targetingBox;
    private static GUITextBlock? statusText;
    private static GUIButton? alphabeticalSortButton;
    private static GUIButton? numericalSortButton;
    private static GUIButton? emptyCardsButton;
    private static GUIImage? previewImage;
    private static GUIButton? portraitPreviewButton;
    private static GUIButton? targetingPreviewButton;
    private static Sprite? portraitSprite;
    private static List<Card> cards = new();
    private static string selectedKey = string.Empty;
    private static string pendingDeleteKey = string.Empty;
    private static int lastIndexRevision = -1;
    private static int lastCatalogRevision = -1;
    private static double nextRefreshTime;
    private static SortMode sortMode = SortMode.Alphabetical;
    private static bool showUndiscoveredCards = true;
    private static PreviewMode previewMode = PreviewMode.Portrait;
    private static KeyboardState previousKeyboardState = Keyboard.GetState();
    private static bool previousPreventPauseMenuToggle;
    private static bool hasPreviousPreventPauseMenuToggle;

    public static bool IsOpen => root is { Visible: true };

    public static void Open()
    {
        if (string.IsNullOrWhiteSpace(Plugin.ModDir)) { return; }
        BestiaryCatalogIndex.Initialize(Plugin.ModDir);
        BestiaryDiscoveryService.Initialize(Plugin.ModDir);
        BestiaryCatalogIndex.BeginRefresh();
        BestiaryDiscoveryService.QueueExistingCharacters();
        Close();
        BuildWindow();
        previousKeyboardState = Keyboard.GetState();
        SetPauseMenuSuppression(true);
        ReloadCards(true);
    }

    public static void Close()
    {
        SetPauseMenuSuppression(false);
        DisposePortrait();
        if (root != null)
        {
            root.RemoveFromGUIUpdateList(true);
            root = null;
        }
        cardList = null;
        detailList = null;
        searchBox = null;
        descriptionBox = null;
        targetingBox = null;
        statusText = null;
        alphabeticalSortButton = null;
        numericalSortButton = null;
        emptyCardsButton = null;
        previewImage = null;
        portraitPreviewButton = null;
        targetingPreviewButton = null;
        previewMode = PreviewMode.Portrait;
        selectedKey = string.Empty;
        pendingDeleteKey = string.Empty;
    }

    public static void UpdateInput()
    {
        KeyboardState currentKeyboard = Keyboard.GetState();
        bool escapeHit =
            currentKeyboard.IsKeyDown(Keys.Escape) &&
            !previousKeyboardState.IsKeyDown(Keys.Escape);

        if (IsOpen && escapeHit)
        {
            Close();
        }

        previousKeyboardState = currentKeyboard;
    }

    private static void SetPauseMenuSuppression(bool suppress)
    {
        if (suppress)
        {
            if (!hasPreviousPreventPauseMenuToggle)
            {
                previousPreventPauseMenuToggle = GUI.PreventPauseMenuToggle;
                hasPreviousPreventPauseMenuToggle = true;
            }
            GUI.PreventPauseMenuToggle = true;
            return;
        }

        if (hasPreviousPreventPauseMenuToggle)
        {
            GUI.PreventPauseMenuToggle = previousPreventPauseMenuToggle;
            hasPreviousPreventPauseMenuToggle = false;
        }
    }

    public static void AddToGUIUpdateList()
    {
        if (root is not { Visible: true }) { return; }
        root.AddToGUIUpdateList(ignoreChildren: false, order: GuiUpdateOrder);
        BestiaryDiscoveryService.TickPortraitWorker();
        BestiaryCatalogIndex.TickRefresh(8);
        double now = Timing.TotalTime;
        int indexRevision = BestiaryCatalogIndex.GetRevision();
        int catalogRevision = BestiaryDiscoveryService.GetCatalogRevision();
        if (now < nextRefreshTime ||
            (indexRevision == lastIndexRevision && catalogRevision == lastCatalogRevision))
        {
            return;
        }
        nextRefreshTime = now + 0.5;
        ReloadCards(false);
    }

    private static void BuildWindow()
    {
        root = new GUIFrame(new RectTransform(Vector2.One, GUI.Canvas), style: null, color: Color.Black * 0.62f)
        {
            CanBeFocused = false
        };
        var window = new GUIFrame(
            new RectTransform(new Vector2(0.688f, 0.72f), root.RectTransform, Anchor.Center),
            "GUIFrame");
        var layout = new GUILayoutGroup(
            new RectTransform(new Vector2(0.97f, 0.96f), window.RectTransform, Anchor.Center),
            isHorizontal: false)
        {
            AbsoluteSpacing = 6
        };

        var header = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.065f), layout.RectTransform), true)
        {
            RelativeSpacing = 0.006f
        };
        var title = new GUITextBlock(
            new RectTransform(new Vector2(0.16f, 1f), header.RectTransform),
            "BESTIARY",
            font: GUIStyle.SubHeadingFont,
            textAlignment: Alignment.CenterLeft)
        {
            CanBeFocused = false,
            TextColor = Color.White
        };
        searchBox = new GUITextBox(
            new RectTransform(new Vector2(0.52f, 1f), header.RectTransform),
            string.Empty,
            textAlignment: Alignment.CenterLeft,
            style: "",
            createPenIcon: false);
        searchBox.ToolTip = "Filter by creature name, species, or source mod.";
        searchBox.OnTextChanged += (_, _) =>
        {
            RebuildCardList();
            return true;
        };
        var refresh = new GUIButton(
            new RectTransform(new Vector2(0.16f, 1f), header.RectTransform),
            "Refresh",
            Alignment.Center,
            "GUIButton");
        refresh.ToolTip = "Incrementally refresh the active creature list and local cards.";
        refresh.OnClicked = (_, _) =>
        {
            BestiaryCatalogIndex.BeginRefresh();
            BestiaryDiscoveryService.QueueExistingCharacters();
            SetStatus("Refreshing active creature prefabs...");
            ReloadCards(false);
            return true;
        };
        var close = new GUIButton(
            new RectTransform(new Vector2(0.142f, 1f), header.RectTransform),
            "Close",
            Alignment.Center,
            "GUIButton");
        close.OnClicked = (_, _) =>
        {
            Close();
            return true;
        };

        var body = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.86f), layout.RectTransform), true)
        {
            AbsoluteSpacing = 8
        };
        var left = new GUIFrame(new RectTransform(new Vector2(0.32f, 1f), body.RectTransform), "GUIFrame");
        var leftLayout = new GUILayoutGroup(
            new RectTransform(new Vector2(0.96f, 0.96f), left.RectTransform, Anchor.Center),
            isHorizontal: false)
        {
            AbsoluteSpacing = 4
        };
        cardList = new GUIListBox(
            new RectTransform(new Vector2(1f, 0.92f), leftLayout.RectTransform),
            isHorizontal: false)
        {
            Spacing = 2,
            AutoHideScrollBar = true
        };
        var listControls = new GUILayoutGroup(
            new RectTransform(new Vector2(1f, 0.075f), leftLayout.RectTransform),
            isHorizontal: true)
        {
            AbsoluteSpacing = 4
        };
        listControls.RectTransform.MinSize = new Point(0, 30);
        alphabeticalSortButton = AddListControlButton(
            listControls,
            "\u2193 ABC",
            "Sort discovered creatures alphabetically.",
            () =>
            {
                sortMode = SortMode.Alphabetical;
                UpdateListControlColors();
                RebuildCardList();
            });
        numericalSortButton = AddListControlButton(
            listControls,
            "\u2193 123",
            "Sort every card by its bestiary number.",
            () =>
            {
                sortMode = SortMode.Numerical;
                UpdateListControlColors();
                RebuildCardList();
            });
        emptyCardsButton = AddListControlButton(
            listControls,
            "...",
            "Show or hide numbered cards for creatures that have not been discovered.",
            () =>
            {
                showUndiscoveredCards = !showUndiscoveredCards;
                UpdateListControlColors();
                RebuildCardList();
            });
        UpdateListControlColors();

        var right = new GUIFrame(new RectTransform(new Vector2(0.68f, 1f), body.RectTransform), "GUIFrame");
        detailList = new GUIListBox(
            new RectTransform(new Vector2(0.97f, 0.97f), right.RectTransform, Anchor.Center),
            isHorizontal: false)
        {
            Spacing = 2,
            AutoHideScrollBar = true
        };

        var statusRow = new GUIFrame(
            new RectTransform(new Vector2(1f, 0.06f), layout.RectTransform),
            style: null);
        statusRow.RectTransform.MinSize = new Point(0, 30);
        statusText = new GUITextBlock(
            new RectTransform(new Vector2(0.72f, 1f), statusRow.RectTransform, Anchor.CenterRight),
            "Loading bestiary...",
            textAlignment: Alignment.CenterRight,
            wrap: true)
        {
            CanBeFocused = false,
            TextColor = new Color(190, 215, 200),
            AutoScaleHorizontal = false,
            AutoScaleVertical = false
        };
    }

    private static void ReloadCards(bool selectFirst)
    {
        if (root == null) { return; }
        string priorSelection = selectedKey;
        cards = LoadCards();
        lastIndexRevision = BestiaryCatalogIndex.GetRevision();
        lastCatalogRevision = BestiaryDiscoveryService.GetCatalogRevision();
        RebuildCardList();
        Card? selection = cards.FirstOrDefault(card =>
            string.Equals(card.Key, priorSelection, StringComparison.OrdinalIgnoreCase));
        if (selection == null && selectFirst) { selection = cards.FirstOrDefault(); }
        if (selection != null)
        {
            SelectCard(selection);
        }
        else if (detailList != null)
        {
            detailList.Content.ClearChildren();
            AddDetailText("No creature cards match the current filter.", Color.Gray, 48);
        }
        RefreshStatus();
    }

    private static void RebuildCardList()
    {
        if (cardList == null) { return; }
        cardList.Content.ClearChildren();
        string filter = (searchBox?.Text ?? string.Empty).Trim();
        IEnumerable<Card> visible = cards.Where(card => showUndiscoveredCards || card.Discovered);
        if (filter.Length > 0)
        {
            visible = visible.Where(card =>
                card.Discovered &&
                (card.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                 card.SpeciesIdentifier.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                 card.SourcePackageName.Contains(filter, StringComparison.OrdinalIgnoreCase)));
        }

        visible = sortMode == SortMode.Numerical
            ? visible
                .OrderBy(card => card.Number <= 0 ? int.MaxValue : card.Number)
                .ThenBy(card => card.Name, StringComparer.OrdinalIgnoreCase)
            : visible
                .OrderBy(card => card.Discovered ? 0 : 1)
                .ThenBy(card => card.Discovered ? card.Name : string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(card => card.Number <= 0 ? int.MaxValue : card.Number);

        foreach (Card card in visible)
        {
            string number = card.Number > 0 ? "#" + card.Number.ToString("000") : "#---";
            string displayName = card.Discovered ? card.Name : ". . .";
            string suffix = card.Discovered && !card.Available ? "  [unavailable]" : string.Empty;
            var button = new GUIButton(
                new RectTransform(new Vector2(1f, 0.055f), cardList.Content.RectTransform),
                number + "  " + displayName + suffix,
                Alignment.CenterLeft,
                "GUIButton")
            {
                UserData = card.Key
            };
            button.RectTransform.MinSize = new Point(0, 36);
            button.ToolTip = card.Discovered
                ? card.SpeciesIdentifier + "\n" + card.SourcePackageName
                : "This creature has not been discovered.";
            if (!card.Discovered || !card.Available)
            {
                button.TextColor = Color.Gray;
            }
            button.OnClicked = (_, _) =>
            {
                SelectCard(card);
                return true;
            };
        }
    }

    private static void SelectCard(Card card)
    {
        if (detailList == null) { return; }
        if (!string.Equals(selectedKey, card.Key, StringComparison.OrdinalIgnoreCase))
        {
            previewMode = PreviewMode.Portrait;
        }
        selectedKey = card.Key;
        pendingDeleteKey = string.Empty;
        DisposePortrait();
        previewImage = null;
        portraitPreviewButton = null;
        targetingPreviewButton = null;
        detailList.Content.ClearChildren();

        if (!card.Discovered)
        {
            var unknownHeading = new GUITextBlock(
                new RectTransform(new Vector2(1f, 0.075f), detailList.Content.RectTransform),
                (card.Number > 0 ? "#" + card.Number.ToString("000") + "  " : string.Empty) + ". . .",
                font: GUIStyle.SubHeadingFont,
                textAlignment: Alignment.CenterLeft)
            {
                CanBeFocused = false,
                TextColor = Color.Gray
            };
            unknownHeading.RectTransform.MinSize = new Point(0, 44);
            AddDetailText(
                "This creature has not been discovered.",
                new Color(170, 190, 180),
                38);
            detailList.BarScroll = 0f;
            return;
        }

        var heading = new GUITextBlock(
            new RectTransform(new Vector2(1f, 0.075f), detailList.Content.RectTransform),
            (card.Number > 0 ? "#" + card.Number.ToString("000") + "  " : string.Empty) + card.Name,
            font: GUIStyle.SubHeadingFont,
            textAlignment: Alignment.CenterLeft,
            wrap: true)
        {
            CanBeFocused = false,
            AutoScaleHorizontal = false,
            AutoScaleVertical = false
        };
        heading.RectTransform.MinSize = new Point(0, 48);

        bool portraitAvailable = card.PortraitPath.Length > 0 && File.Exists(card.PortraitPath);
        string targetingPath = portraitAvailable
            ? GetTargetingPreviewPath(card.PortraitPath)
            : string.Empty;
        bool targetingAvailable = targetingPath.Length > 0 && File.Exists(targetingPath);
        if (!targetingAvailable) { previewMode = PreviewMode.Portrait; }
        AddIdentityAndPreviewControls(card, portraitAvailable, targetingPath, targetingAvailable);

        if (!card.Available)
        {
            AddDetailText(
                "This creature is not available in the currently loaded content. Its source mod may be disabled or removed.",
                new Color(255, 190, 90),
                56);
        }
        if (card.GenerationError.Length > 0)
        {
            AddDetailText(card.GenerationError, new Color(255, 120, 100), 52);
        }

        if (portraitAvailable)
        {
            try
            {
                string previewPath = previewMode == PreviewMode.Targeting
                    ? targetingPath
                    : card.PortraitPath;
                portraitSprite = LoadPortraitSpriteFromMemory(previewPath);
                var imageFrame = new GUIFrame(
                    new RectTransform(new Vector2(1f, 0.43f), detailList.Content.RectTransform),
                    "GUIFrame");
                imageFrame.RectTransform.MinSize = new Point(0, 260);
                previewImage = new GUIImage(
                    new RectTransform(new Vector2(0.98f, 0.98f), imageFrame.RectTransform, Anchor.Center),
                    portraitSprite,
                    scaleToFit: true);
                UpdatePreviewControlColors();
            }
            catch (Exception ex)
            {
                DisposePortrait();
                AddDetailText("Could not load portrait: " + ex.Message, new Color(255, 120, 100), 52);
            }
        }
        else
        {
            AddDetailText(
                card.Available
                    ? "No local portrait has been generated. Use either portrait button to generate one from the loaded creature definition."
                    : "No local portrait is available.",
                Color.Gray,
                58);
        }
        AddPortraitButtons(card);

        AddEditorLabel("DESCRIPTION");
        descriptionBox = AddEditor(card.Description);
        AddEditorLabel("TARGETING ADVICE");
        targetingBox = AddEditor(card.Targeting);

        AddSummarySection("BIOLOGY", card.Biology);
        AddSummarySection("MOVEMENT", card.Movement);
        AddSummarySection("BEHAVIOR", card.Behavior);
        AddSummarySection("THREATS", card.Threats);
        AddSummarySection("HABITAT", card.Habitat);
        AddSummarySection("LOOT", card.Loot);

        AddActionButtons(card);
        detailList.BarScroll = 0f;
    }

    private static void AddIdentityAndPreviewControls(
        Card card,
        bool portraitAvailable,
        string targetingPath,
        bool targetingAvailable)
    {
        var row = new GUIFrame(
            new RectTransform(new Vector2(1f, 0.055f), detailList!.Content.RectTransform),
            style: null)
        {
            CanBeFocused = false
        };
        row.RectTransform.MinSize = new Point(0, 34);
        var identity = new GUITextBlock(
            new RectTransform(
                new Vector2(portraitAvailable ? 0.68f : 1f, 1f),
                row.RectTransform,
                Anchor.CenterLeft),
            card.SpeciesIdentifier + " | " + card.SourcePackageName +
            (card.Size.Length > 0 ? " | " + card.Size : string.Empty),
            textAlignment: Alignment.CenterLeft,
            wrap: false)
        {
            CanBeFocused = false,
            TextColor = new Color(170, 205, 190),
            AutoScaleHorizontal = true,
            AutoScaleVertical = false
        };
        if (!portraitAvailable) { return; }

        var controls = new GUILayoutGroup(
            new RectTransform(new Vector2(0.30f, 0.72f), row.RectTransform, Anchor.CenterRight),
            isHorizontal: true)
        {
            AbsoluteSpacing = 4
        };

        portraitPreviewButton = new GUIButton(
            new RectTransform(new Vector2(0.5f, 1f), controls.RectTransform),
            "portrait",
            Alignment.Center,
            "GUIButtonSmall")
        {
            ToolTip = "Show the creature portrait."
        };
        portraitPreviewButton.OnClicked = (_, _) =>
        {
            SwitchPreview(card.PortraitPath, PreviewMode.Portrait);
            return true;
        };

        targetingPreviewButton = new GUIButton(
            new RectTransform(new Vector2(0.5f, 1f), controls.RectTransform),
            "vuln. map",
            Alignment.Center,
            "GUIButtonSmall")
        {
            Enabled = targetingAvailable,
            ToolTip = targetingAvailable
                ? "Show armor, exposed anatomy, and vulnerable regions."
                : "No vulnerability map has been generated for this creature."
        };
        targetingPreviewButton.OnClicked = (_, _) =>
        {
            if (targetingPreviewButton.Enabled)
            {
                SwitchPreview(targetingPath, PreviewMode.Targeting);
            }
            return true;
        };
    }

    private static void SwitchPreview(string path, PreviewMode mode)
    {
        if (previewImage == null || previewMode == mode || !File.Exists(path)) { return; }
        try
        {
            Sprite replacement = LoadPortraitSpriteFromMemory(path);
            Sprite? previous = portraitSprite;
            portraitSprite = replacement;
            previewImage.Sprite = replacement;
            previewMode = mode;
            UpdatePreviewControlColors();
            if (previous != null)
            {
                try { previous.Remove(); }
                catch { }
            }
        }
        catch (Exception ex)
        {
            SetStatus("Could not load preview: " + ex.Message);
        }
    }

    private static void UpdatePreviewControlColors()
    {
        Color active = new(220, 210, 150);
        Color inactive = new(175, 195, 185);
        if (portraitPreviewButton != null)
        {
            portraitPreviewButton.TextColor = previewMode == PreviewMode.Portrait ? active : inactive;
        }
        if (targetingPreviewButton != null)
        {
            targetingPreviewButton.TextColor = !targetingPreviewButton.Enabled
                ? Color.Gray
                : previewMode == PreviewMode.Targeting ? active : inactive;
        }
    }

    private static string GetTargetingPreviewPath(string portraitPath)
    {
        string? directory = Path.GetDirectoryName(portraitPath);
        if (string.IsNullOrWhiteSpace(directory)) { return string.Empty; }
        return Path.Combine(
            directory,
            Path.GetFileNameWithoutExtension(portraitPath) + " - targeting.jpg");
    }

    private static void AddPortraitButtons(Card card)
    {
        bool generationBusy =
            BestiaryDiscoveryService.IsPortraitRegenerationBusy(card.SpeciesIdentifier) ||
            BestiaryDiscoveryService.IsDescriptionRegenerationBusy(card.SpeciesIdentifier);
        var portraitRow = AddButtonRow(30);
        AddButton(portraitRow, "Regenerate from creature file", 0.5f, () =>
        {
            RegeneratePortrait(card, "midpoint rest");
        }, card.Available && !generationBusy, "GUIButtonSmall");
        AddButton(portraitRow, "Regenerate from animation", 0.5f, () =>
        {
            RegeneratePortrait(card, "animation target");
        }, card.Available && !generationBusy, "GUIButtonSmall");
    }

    private static void AddActionButtons(Card card)
    {
        if (detailList == null) { return; }
        bool portraitBusy = BestiaryDiscoveryService.IsPortraitRegenerationBusy(card.SpeciesIdentifier);
        bool descriptionBusy = BestiaryDiscoveryService.IsDescriptionRegenerationBusy(card.SpeciesIdentifier);
        bool generationBusy = portraitBusy || descriptionBusy;
        var editRow = AddButtonRow(42);
        AddButton(editRow, "Save Edits", 0.25f, () =>
        {
            BestiaryCatalogIndex.SaveCardOverride(
                card.Key,
                descriptionBox?.Text ?? string.Empty,
                targetingBox?.Text ?? string.Empty);
            ReloadCards(false);
            SetStatus("Saved local edits for " + card.Name + ".");
        });
        AddButton(editRow, "Revert Edits", 0.25f, () =>
        {
            BestiaryCatalogIndex.RevertCardOverride(card.Key);
            ReloadCards(false);
            SetStatus("Reverted local edits for " + card.Name + ".");
        });
        AddButton(editRow, "Open Gallery", 0.25f, () =>
        {
            string error = BestiaryDiscoveryService.OpenPortraitGallery(Plugin.ModDir);
            SetStatus(error.Length == 0 ? "Opened the local portrait gallery." : error);
        });
        AddButton(editRow, "Delete Card", 0.25f, () =>
        {
            if (!string.Equals(pendingDeleteKey, card.Key, StringComparison.OrdinalIgnoreCase))
            {
                pendingDeleteKey = card.Key;
                SetStatus("Press Delete Card again to remove the local card and generated images.");
                return;
            }
            BestiaryCatalogIndex.HideCardUntilRediscovered(card.Key);
            BestiaryDiscoveryService.DeleteGeneratedEntry(card.Key);
            pendingDeleteKey = string.Empty;
            SetStatus("Deleted " + card.Name + ". A later encounter can rediscover it.");
            ReloadCards(true);
        });

        var generationRow = AddButtonRow(42);
        AddButton(generationRow, "Regenerate Description", 1f, () =>
        {
            bool queued = BestiaryDiscoveryService.RequestDescriptionRegeneration(card.Key);
            SetStatus(queued
                ? "Description queued for " + card.Name + "."
                : "A generated portrait is required before the description can be regenerated.");
        }, card.PortraitPath.Length > 0 && !generationBusy);
    }

    private static void RegeneratePortrait(Card card, string poseMode)
    {
        string error = BestiaryDiscoveryService.RegeneratePortraitNow(card.SpeciesIdentifier, poseMode);
        if (error.Length > 0)
        {
            SetStatus(error);
            return;
        }
        ReloadCards(false);
    }

    private static GUIButton AddListControlButton(
        GUILayoutGroup row,
        string label,
        string toolTip,
        Action action)
    {
        var button = new GUIButton(
            new RectTransform(new Vector2(0.25f, 1f), row.RectTransform),
            label,
            Alignment.Center,
            "GUIButton")
        {
            ToolTip = toolTip,
            Font = GUIStyle.MonospacedFont
        };
        button.OnClicked = (_, _) =>
        {
            action();
            return true;
        };
        return button;
    }

    private static void UpdateListControlColors()
    {
        Color active = new(220, 210, 150);
        Color inactive = new(175, 195, 185);
        if (alphabeticalSortButton != null)
        {
            alphabeticalSortButton.TextColor = sortMode == SortMode.Alphabetical ? active : inactive;
        }
        if (numericalSortButton != null)
        {
            numericalSortButton.TextColor = sortMode == SortMode.Numerical ? active : inactive;
        }
        if (emptyCardsButton != null)
        {
            emptyCardsButton.TextColor = showUndiscoveredCards ? active : inactive;
        }
    }

    private static GUILayoutGroup AddButtonRow(int height)
    {
        var row = new GUILayoutGroup(
            new RectTransform(new Vector2(1f, 0.065f), detailList!.Content.RectTransform),
            isHorizontal: true)
        {
            AbsoluteSpacing = 5
        };
        row.RectTransform.MinSize = new Point(0, height);
        return row;
    }

    private static void AddButton(
        GUILayoutGroup row,
        string label,
        float width,
        Action action,
        bool enabled = true,
        string style = "GUIButton")
    {
        var button = new GUIButton(
            new RectTransform(new Vector2(width, 1f), row.RectTransform),
            label,
            Alignment.Center,
            style)
        {
            Enabled = enabled
        };
        button.OnClicked = (_, _) =>
        {
            if (button.Enabled) { action(); }
            return true;
        };
    }

    private static GUITextBox AddEditor(string text)
    {
        const int verticalPadding = 16;
        int minimumHeight = verticalPadding +
            Math.Max(14, (int)Math.Ceiling(GUIStyle.Font.LineHeight));
        var fieldFrame = new GUIFrame(
            new RectTransform(new Vector2(1f, 0.16f), detailList!.Content.RectTransform),
            "GUITextBox");

        var editor = new GUITextBox(
            new RectTransform(Vector2.One, fieldFrame.RectTransform, Anchor.Center),
            text,
            textAlignment: Alignment.TopLeft,
            wrap: true,
            style: "GUITextBoxNoStyle",
            createPenIcon: false);
        editor.Padding = new Vector4(8f, 8f, 8f, 8f);
        editor.OverflowClip = true;
        editor.TextBlock.AutoScaleHorizontal = false;
        editor.TextBlock.AutoScaleVertical = false;
        void ResizeToContent()
        {
            fieldFrame.RectTransform.MinSize = new Point(
                0,
                MeasureWrappedTextHeight(editor.Text, minimumHeight, 480, verticalPadding));
        }
        ResizeToContent();
        editor.OnTextChanged += (_, _) =>
        {
            ResizeToContent();
            return true;
        };
        return editor;
    }

    private static void AddEditorLabel(string label)
    {
        var block = new GUITextBlock(
            new RectTransform(new Vector2(1f, 0.04f), detailList!.Content.RectTransform),
            label,
            font: GUIStyle.SmallFont,
            textAlignment: Alignment.CenterLeft)
        {
            CanBeFocused = false,
            TextColor = new Color(220, 210, 150)
        };
        block.RectTransform.MinSize = new Point(0, 20);
    }

    private static void AddSummarySection(string label, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) { return; }
        AddEditorLabel(label);
        int height = MeasureWrappedTextHeight(text, 30, 130);
        AddDetailText(text, Color.White, height);
    }

    private static int MeasureWrappedTextHeight(
        string text,
        int minimum,
        int maximum,
        int verticalPadding = 6)
    {
        if (detailList == null || string.IsNullOrWhiteSpace(text)) { return minimum; }
        try
        {
            float width = Math.Max(180f, detailList.Content.Rect.Width - 20f);
            string wrapped = GUIStyle.Font.WrapText(text, width);
            int lines = 1 + wrapped.Count(character => character == '\n');
            int lineHeight = Math.Max(14, (int)Math.Ceiling(GUIStyle.Font.LineHeight));
            return Math.Clamp(verticalPadding + lines * lineHeight, minimum, maximum);
        }
        catch
        {
            return Math.Clamp(verticalPadding + 18 + text.Length / 80 * 16, minimum, maximum);
        }
    }

    private static void AddDetailText(string text, Color color, int height)
    {
        if (detailList == null) { return; }
        var block = new GUITextBlock(
            new RectTransform(new Vector2(1f, 0.07f), detailList.Content.RectTransform),
            text,
            textAlignment: Alignment.TopLeft,
            wrap: true)
        {
            CanBeFocused = false,
            TextColor = color,
            AutoScaleHorizontal = false,
            AutoScaleVertical = false
        };
        block.RectTransform.MinSize = new Point(0, height);
    }

    private static void RefreshStatus()
    {
        string portraitStatus = BestiaryDiscoveryService.ConsumePortraitRegenerationStatus(selectedKey);
        if (portraitStatus.Length > 0)
        {
            SetStatus(portraitStatus);
            return;
        }
        string descriptionStatus = BestiaryDiscoveryService.ConsumeDescriptionRegenerationStatus(selectedKey);
        if (descriptionStatus.Length > 0)
        {
            SetStatus(descriptionStatus);
            return;
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(BestiaryCatalogIndex.GetManifestStatusJson());
            JsonElement rootElement = document.RootElement;
            bool complete = ReadBool(rootElement, "Complete");
            int total = ReadInt(rootElement, "Total");
            int scanned = ReadInt(rootElement, "Scanned");
            bool matches = ReadBool(rootElement, "MatchesServer", true);
            int discovered = ReadInt(rootElement, "Discovered");
            string status = complete
                ? "Cards: " + cards.Count + " | active creatures: " + total + " | discovered: " + discovered
                : "Refreshing active creatures: " + scanned + " scanned...";
            if (!matches)
            {
                status += " | Server/client creature manifests differ; server discovery numbers take precedence.";
            }
            SetStatus(status);
        }
        catch (Exception ex)
        {
            SetStatus("Could not read bestiary status: " + ex.Message);
        }
    }

    private static void SetStatus(string text)
    {
        if (statusText != null) { statusText.Text = text; }
    }

    private static List<Card> LoadCards()
    {
        var byKey = new Dictionary<string, Card>(StringComparer.OrdinalIgnoreCase);
        LoadCatalog(Path.Combine(Plugin.ModDir, "Data", "Bestiary.json"), byKey, curated: true);
        LoadCatalogJson(BestiaryDiscoveryService.GetCatalogJson(), byKey, curated: false);

        var manifestByKey = new Dictionary<string, ManifestItem>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using JsonDocument manifest = JsonDocument.Parse(BestiaryCatalogIndex.GetManifestJson());
            if (manifest.RootElement.TryGetProperty("Items", out JsonElement items) &&
                items.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in items.EnumerateArray())
                {
                    string key = ReadString(item, "CanonicalId");
                    if (key.Length == 0) { continue; }
                    manifestByKey[key] = new ManifestItem
                    {
                        Number = ReadInt(item, "Number"),
                        Name = ReadString(item, "Name"),
                        SpeciesIdentifier = ReadString(item, "SpeciesIdentifier"),
                        SourcePackageName = ReadString(item, "SourcePackageName")
                    };
                }
            }
        }
        catch { }

        try
        {
            using JsonDocument discoveries = JsonDocument.Parse(BestiaryCatalogIndex.GetDiscoveriesJson());
            if (discoveries.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement discovery in discoveries.RootElement.EnumerateArray())
                {
                    string key = ReadString(discovery, "CanonicalId");
                    if (key.Length == 0) { continue; }
                    bool hasLocalCard = byKey.TryGetValue(key, out Card? existingCard) && existingCard != null;
                    bool hasDisplayableCard = hasLocalCard && !existingCard!.Pending;
                    Card card;
                    if (!hasLocalCard)
                    {
                        card = new Card
                        {
                            Key = key
                        };
                        byKey[key] = card;
                    }
                    else
                    {
                        card = existingCard!;
                    }
                    card.Discovered = hasDisplayableCard;
                    int serverNumber = ReadInt(discovery, "Number");
                    if (serverNumber > 0) { card.Number = serverNumber; }
                }
            }
        }
        catch { }

        foreach ((string key, ManifestItem manifest) in manifestByKey)
        {
            if (!byKey.TryGetValue(key, out Card? card))
            {
                card = new Card { Key = key };
                byKey[key] = card;
            }
            if (card.Number <= 0) { card.Number = manifest.Number; }
            card.Available = true;
            if (card.Name.Length == 0) { card.Name = manifest.Name; }
            if (card.SpeciesIdentifier.Length == 0) { card.SpeciesIdentifier = manifest.SpeciesIdentifier; }
            if (card.SourcePackageName.Length == 0) { card.SourcePackageName = manifest.SourcePackageName; }
        }

        try
        {
            using JsonDocument overrides = JsonDocument.Parse(BestiaryCatalogIndex.GetOverridesJson());
            if (overrides.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in overrides.RootElement.EnumerateObject())
                {
                    if (!byKey.TryGetValue(property.Name, out Card? card)) { continue; }
                    if (ReadBool(property.Value, "Hidden"))
                    {
                        card.Hidden = true;
                        card.Discovered = false;
                        continue;
                    }
                    bool hasDescription = ReadBool(property.Value, "HasDescription") ||
                        property.Value.TryGetProperty("Description", out _);
                    bool hasTargeting = ReadBool(property.Value, "HasTargeting") ||
                        property.Value.TryGetProperty("Targeting", out _);
                    if (hasDescription) { card.Description = ReadString(property.Value, "Description"); }
                    if (hasTargeting) { card.Targeting = ReadString(property.Value, "Targeting"); }
                }
            }
        }
        catch { }

        return byKey.Values
            .OrderBy(card => card.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(card => card.SpeciesIdentifier, StringComparer.OrdinalIgnoreCase)
            .ThenBy(card => card.SourcePackageName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void LoadCatalog(string path, Dictionary<string, Card> cardsByKey, bool curated)
    {
        if (!File.Exists(path)) { return; }
        LoadCatalogJson(File.ReadAllText(path), cardsByKey, curated);
    }

    private static void LoadCatalogJson(string json, Dictionary<string, Card> cardsByKey, bool curated)
    {
        if (string.IsNullOrWhiteSpace(json)) { return; }
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) { return; }
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            JsonElement entry = property.Value;
            string species = ReadString(entry, "SpeciesIdentifier", property.Name);
            string key = BestiaryCatalogIndex.NormalizeKey(species);
            if (key.Length == 0) { continue; }
            if (!cardsByKey.TryGetValue(key, out Card? card))
            {
                card = new Card { Key = key };
                cardsByKey[key] = card;
            }
            if (curated) { card.Curated = true; }
            bool useGeneratedNarrative = !curated &&
                card.Curated &&
                ReadBool(entry, "ManualDescriptionRequested");

            string portraitStoredPath = ReadString(entry, "PortraitPath");
            if (portraitStoredPath.Length > 0)
            {
                card.PortraitPath = Path.GetFullPath(Path.Combine(
                    Plugin.ModDir,
                    portraitStoredPath.Replace('/', Path.DirectorySeparatorChar)));
            }

            if (curated || card.Name.Length == 0) { card.Name = ReadString(entry, "Name", species); }
            if (curated || card.SpeciesIdentifier.Length == 0) { card.SpeciesIdentifier = species; }
            if (curated || card.SourcePackageName.Length == 0)
            {
                card.SourcePackageName = ReadString(entry, "SourcePackageName", "Unknown package");
            }
            if (curated || card.Description.Length == 0 || useGeneratedNarrative)
            {
                card.Description = ReadString(entry, "Description");
            }
            card.Size = ReadString(entry, "Size", card.Size);
            string status = ReadString(entry, "Status");
            if (!curated && !card.Curated)
            {
                card.Pending = status is "portrait_ready" or "vision_pending";
            }
            string portraitError = ReadString(entry, "PortraitError");
            string visionError = ReadString(entry, "VisionError");
            if (portraitError.Length > 0)
            {
                card.GenerationError = "Portrait generation failed: " + portraitError;
            }
            else if (visionError.Length > 0)
            {
                card.GenerationError = "Description generation failed: " + visionError;
            }
            else if (!curated && !card.Pending && status.Length > 0 && status != "described")
            {
                card.GenerationError = "Generation status: " + status.Replace('_', ' ');
            }

            if (entry.TryGetProperty("Summary", out JsonElement summary) &&
                summary.ValueKind == JsonValueKind.Object)
            {
                if (curated || card.Biology.Length == 0) { card.Biology = ReadString(summary, "Biology"); }
                if (curated || card.Movement.Length == 0) { card.Movement = ReadString(summary, "Movement"); }
                if (curated || card.Behavior.Length == 0) { card.Behavior = ReadString(summary, "Behavior"); }
                if (curated || card.Threats.Length == 0) { card.Threats = ReadString(summary, "Threats"); }
                if (curated || card.Habitat.Length == 0) { card.Habitat = ReadString(summary, "Habitat"); }
                if (curated || card.Loot.Length == 0) { card.Loot = ReadString(summary, "Loot"); }
                if (curated || card.Targeting.Length == 0 || useGeneratedNarrative)
                {
                    card.Targeting = ReadString(summary, "Targeting");
                }
            }
        }
    }

    private static Sprite LoadPortraitSpriteFromMemory(string path)
    {
        byte[] encodedImage = File.ReadAllBytes(path);
        using var stream = new MemoryStream(encodedImage, writable: false);
        Texture2D texture = TextureLoader.FromStream(
            stream,
            path: path,
            compress: false);
        if (texture == null)
        {
            throw new InvalidOperationException("The portrait texture could not be decoded.");
        }

        try
        {
            var sprite = new Sprite(
                texture,
                sourceRectangle: null,
                newOffset: null,
                newRotation: 0.0f,
                path: null)
            {
                RelativeOrigin = Vector2.One * 0.5f
            };
            return sprite;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    private static void DisposePortrait()
    {
        if (portraitSprite == null) { return; }
        try { portraitSprite.Remove(); }
        catch { }
        portraitSprite = null;
    }

    private static string ReadString(JsonElement element, string property, string fallback = "")
    {
        if (!element.TryGetProperty(property, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return fallback;
        }
        return value.GetString() ?? fallback;
    }

    private static int ReadInt(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out JsonElement value) && value.TryGetInt32(out int result)
            ? result
            : 0;
    }

    private static bool ReadBool(JsonElement element, string property, bool fallback = false)
    {
        if (!element.TryGetProperty(property, out JsonElement value)) { return fallback; }
        return value.ValueKind == JsonValueKind.True ||
            (value.ValueKind != JsonValueKind.False && fallback);
    }

    private sealed class Card
    {
        public string Key { get; set; } = string.Empty;
        public int Number { get; set; }
        public string Name { get; set; } = string.Empty;
        public string SpeciesIdentifier { get; set; } = string.Empty;
        public string SourcePackageName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Size { get; set; } = string.Empty;
        public string Biology { get; set; } = string.Empty;
        public string Movement { get; set; } = string.Empty;
        public string Behavior { get; set; } = string.Empty;
        public string Threats { get; set; } = string.Empty;
        public string Habitat { get; set; } = string.Empty;
        public string Loot { get; set; } = string.Empty;
        public string Targeting { get; set; } = string.Empty;
        public string PortraitPath { get; set; } = string.Empty;
        public string GenerationError { get; set; } = string.Empty;
        public bool Available { get; set; }
        public bool Discovered { get; set; }
        public bool Pending { get; set; }
        public bool Hidden { get; set; }
        public bool Curated { get; set; }
    }

    private enum SortMode
    {
        Alphabetical,
        Numerical
    }

    private enum PreviewMode
    {
        Portrait,
        Targeting
    }

    private sealed class ManifestItem
    {
        public int Number { get; set; }
        public string Name { get; set; } = string.Empty;
        public string SpeciesIdentifier { get; set; } = string.Empty;
        public string SourcePackageName { get; set; } = string.Empty;
    }
}
