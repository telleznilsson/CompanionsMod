using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>Personalización cosmética temporal del acompañante ya contratado.</summary>
    public class GuiCompanionAppearance : GuiDialog
    {
        readonly Entity entity;
        readonly Action<GuiCompanionAppearance, CompanionAppearancePacket> sendRequest;
        readonly List<CompanionAppearance.Choice> choices;
        readonly string[] originalCodes;
        readonly string[] originalVariants;
        ElementBounds previewBounds;
        string draftName;
        bool confirmed;
        bool rotateCharacter;
        float yaw = -GameMath.PIHALF + 0.3f;
        float previewZoom = 0.9f;
        readonly Vec4f lightPos = new Vec4f(-1, -1, 0, 0).NormalizeXYZ();
        readonly Matrixf renderMatrix = new Matrixf();

        public long EntityId => entity?.EntityId ?? 0L;
        public override string ToggleKeyCombinationCode => null;
        public override bool PrefersUngrabbedMouse => true;
        public override double DrawOrder => 0.25;

        public GuiCompanionAppearance(ICoreClientAPI capi, Entity entity,
            Action<GuiCompanionAppearance, CompanionAppearancePacket> sendRequest) : base(capi)
        {
            this.entity = entity;
            this.sendRequest = sendRequest;
            choices = CompanionAppearance.Collect(entity, capi);
            originalCodes = new string[choices.Count];
            originalVariants = new string[choices.Count];
            for (int i = 0; i < choices.Count; i++)
            {
                originalCodes[i] = choices[i].Code;
                originalVariants[i] = choices[i].Variants[choices[i].Index];
            }
            draftName = CompanionAppearance.CurrentName(entity);
            int leftHeight = GetColumnHeight(true);
            int rightHeight = GetColumnHeight(false);
            // Reserva altura adicional para las paletas de color con varias filas.
            int height = Math.Max(560, 190 + Math.Max(leftHeight, rightHeight));
            Compose(height);
        }

        static int ChoiceLayoutHeight(CompanionAppearance.Choice choice)
        {
            if (choice?.UseColorPicker != true || choice.Colors == null || choice.Colors.Length == 0)
                return 54;

            // AddColorListPicker usa muestras de 22 px con 5 px de separación.
            // Con 180 px de ancho caben siete muestras por fila.
            int swatchRows = (choice.Colors.Length + 6) / 7;
            return 54 + Math.Max(0, swatchRows - 1) * 27;
        }

        int GetColumnHeight(bool left)
        {
            int height = 0;
            foreach (var choice in choices)
            {
                if (IsLeftChoice(choice) == left)
                    height += ChoiceLayoutHeight(choice);
            }
            return height;
        }

        static bool IsLeftChoice(CompanionAppearance.Choice choice)
        {
            string code = (choice?.Code ?? "").ToLowerInvariant();
            return code.Contains("skin") || code.Contains("eye") || code.Contains("underwear")
                || code.Contains("voice");
        }

        void Compose(int height)
        {
            const int width = 930;
            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
            ElementBounds bgBounds = ElementBounds.Fixed(0, 0, width, height);
            previewBounds = ElementBounds.Fixed(320, 96, 290, height - 205).WithParent(bgBounds);
            ElementBounds nameLabel = ElementBounds.Fixed(22, 38, 110, 22);
            ElementBounds nameInput = ElementBounds.Fixed(132, 34, 270, 30);
            ElementBounds leftTitle = ElementBounds.Fixed(22, 78, 270, 24);
            ElementBounds rightTitle = ElementBounds.Fixed(638, 78, 270, 24);
            ElementBounds previewTitle = ElementBounds.Fixed(320, 68, 290, 22);
            ElementBounds info = ElementBounds.Fixed(320, height - 102, 290, 42);
            ElementBounds confirm = ElementBounds.Fixed(374, height - 48, 180, 30);

            var composer = capi.Gui
                .CreateCompo("companionsmod-appearance", dialogBounds)
                .AddShadedDialogBG(bgBounds)
                .AddDialogTitleBar(Lang.Get("companionsmod:dlg-customize-title"), OnCancel)
                .BeginChildElements(bgBounds)
                    .AddInset(previewBounds, 2)
                    .AddStaticText(Lang.Get("companionsmod:dlg-name"), CairoFont.WhiteSmallText(), nameLabel)
                    .AddTextInput(nameInput, OnName, CairoFont.WhiteSmallText(), "companionName")
                    .AddStaticText(Lang.Get("companionsmod:appearance-skin-voice"), CairoFont.WhiteSmallText(), leftTitle)
                    .AddStaticText(Lang.Get("companionsmod:appearance-hair-face"), CairoFont.WhiteSmallText(), rightTitle)
                    .AddStaticText(Lang.Get("companionsmod:appearance-preview"), CairoFont.WhiteSmallText(), previewTitle)
                    .AddStaticText(Lang.Get("companionsmod:appearance-preview-info"), CairoFont.WhiteDetailText(), info);

            double leftY = 108;
            double rightY = 108;
            for (int i = 0; i < choices.Count; i++)
            {
                CompanionAppearance.Choice choice = choices[i];
                bool left = IsLeftChoice(choice);
                double x = left ? 22 : 638;
                double y = left ? leftY : rightY;
                int captured = i;
                string[] values = (string[])choice.Variants.Clone();
                string[] names = new string[values.Length];
                for (int n = 0; n < values.Length; n++) names[n] = DisplayVariant(choice.Code, values[n]);
                string partLabel = Lang.GetIfExists("skinpart-" + choice.Code);
                if (string.IsNullOrWhiteSpace(partLabel)) partLabel = choice.Label;

                composer.AddStaticText(partLabel, CairoFont.WhiteSmallText(), ElementBounds.Fixed(x, y, 270, 20));

                string colorKey = "appearance-color-" + i;
                if (choice.UseColorPicker && choice.Colors != null && choice.Colors.Length == values.Length)
                {
                    composer.AddColorListPicker(choice.Colors,
                        selectedIndex => OnColorChanged(captured, selectedIndex),
                        ElementBounds.Fixed(x, y + 24, 22, 22), 180, colorKey);
                }
                else
                {
                    composer.AddDropDown(values, names, choice.Index,
                        (code, selected) => OnVariantChanged(captured, code, selected),
                        ElementBounds.Fixed(x, y + 22, 270, 28), "appearance-part-" + i);
                }

                if (left) leftY += ChoiceLayoutHeight(choice);
                else rightY += ChoiceLayoutHeight(choice);
            }

            composer
                .AddSmallButton(Lang.Get("companionsmod:dlg-customize-confirm"), OnConfirm, confirm)
                .EndChildElements()
                .Compose();

            SingleComposer = composer;
            SingleComposer.GetTextInput("companionName")?.SetValue(draftName ?? "");

            for (int i = 0; i < choices.Count; i++)
            {
                CompanionAppearance.Choice choice = choices[i];
                if (!choice.UseColorPicker || choice.Colors == null || choice.Colors.Length != choice.Variants.Length)
                    continue;

                string colorKey = "appearance-color-" + i;
                SingleComposer.ColorListPickerSetValue(colorKey, choice.Index);
                for (int n = 0; n < choice.Variants.Length; n++)
                {
                    GuiElementColorListPicker swatch = SingleComposer.GetColorListPicker(colorKey + "-" + n);
                    if (swatch == null) continue;
                    swatch.ShowToolTip = true;
                    string tooltip = Lang.GetIfExists("color-" + choice.Variants[n]);
                    swatch.TooltipText = string.IsNullOrWhiteSpace(tooltip)
                        ? DisplayVariant(choice.Code, choice.Variants[n])
                        : tooltip;
                }
            }
        }

        static string DisplayVariant(string partCode, string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return "-";
            string translated = Lang.GetIfExists("skinpart-" + partCode + "-" + code);
            if (!string.IsNullOrWhiteSpace(translated)) return translated;
            int colon = code.IndexOf(':');
            if (colon >= 0 && colon + 1 < code.Length) code = code.Substring(colon + 1);
            code = code.Replace('-', ' ').Replace('_', ' ');
            return char.ToUpperInvariant(code[0]) + code.Substring(1);
        }

        void OnName(string value) { draftName = value; }

        void OnVariantChanged(int index, string code, bool selected)
        {
            if (!selected || index < 0 || index >= choices.Count) return;
            CompanionAppearance.Choice choice = choices[index];
            int selectedIndex = Array.IndexOf(choice.Variants, code);
            SetChoice(index, selectedIndex);
        }

        void OnColorChanged(int index, int selectedIndex)
        {
            SetChoice(index, selectedIndex);
        }

        void SetChoice(int index, int selectedIndex)
        {
            if (index < 0 || index >= choices.Count) return;
            CompanionAppearance.Choice choice = choices[index];
            if (selectedIndex < 0 || selectedIndex >= choice.Variants.Length || selectedIndex == choice.Index)
                return;

            choice.Index = selectedIndex;
            Preview(choice);
        }

        void Preview(CompanionAppearance.Choice choice)
        {
            EntityBehaviorExtraSkinnable skin = entity?.GetBehavior<EntityBehaviorExtraSkinnable>();
            if (skin == null || choice?.Variants == null || choice.Variants.Length == 0) return;
            string variantCode = choice.Variants[choice.Index];
            bool voicePart = string.Equals(choice.Code, "voicetype", StringComparison.OrdinalIgnoreCase)
                || string.Equals(choice.Code, "voicepitch", StringComparison.OrdinalIgnoreCase);
            skin.selectSkinPart(choice.Code, variantCode, retesselateShape: true, playVoice: false);

            // Vanilla's ExtraSkinnable.PlayVoice preview is restricted to EntityPlayer.talkUtil.
            // Companions are EntityAgent NPCs, so play the selected variant's own sound at
            // the NPC position and apply the selected pitch explicitly.
            if (voicePart) PlayVoicePreview(skin);
        }

        void PlayVoicePreview(EntityBehaviorExtraSkinnable skin)
        {
            if (skin?.AvailableSkinPartsByCode == null || capi?.World == null || entity == null) return;
            if (!skin.AvailableSkinPartsByCode.TryGetValue("voicetype", out SkinnablePart voicePart)
                || voicePart?.VariantsByCode == null) return;

            string voiceCode = skin.VoiceType;
            string pitchCode = skin.VoicePitch;
            foreach (CompanionAppearance.Choice choice in choices)
            {
                if (string.Equals(choice.Code, "voicetype", StringComparison.OrdinalIgnoreCase))
                    voiceCode = choice.Variants[choice.Index];
                else if (string.Equals(choice.Code, "voicepitch", StringComparison.OrdinalIgnoreCase))
                    pitchCode = choice.Variants[choice.Index];
            }

            if (string.IsNullOrWhiteSpace(voiceCode)
                || !voicePart.VariantsByCode.TryGetValue(voiceCode, out SkinnablePartVariant voiceVariant)
                || voiceVariant?.Sound == null) return;

            float pitch = 1f;
            switch ((pitchCode ?? "medium").ToLowerInvariant())
            {
                case "verylow": pitch = 0.6f; break;
                case "low": pitch = 0.8f; break;
                case "high": pitch = 1.2f; break;
                case "veryhigh": pitch = 1.4f; break;
            }

            capi.World.PlaySoundAt(voiceVariant.Sound, entity, null, pitch, 24f, 0.8f);
        }

        public override void OnRenderGUI(float deltaTime)
        {
            base.OnRenderGUI(deltaTime);
            if (!IsOpened() || entity == null || !entity.Alive || previewBounds == null) return;

            bool matrixPushed = false;
            bool scissorPushed = false;
            try
            {
                // Reproduce el render paper-doll vanilla: rotación, luz, zoom y recorte del panel.
                capi.Render.GlPushMatrix();
                matrixPushed = true;
                if (focused) capi.Render.GlTranslate(0, 0, 150);
                capi.Render.GlRotate(-14, 1, 0, 0);

                renderMatrix.Identity();
                renderMatrix.RotateXDeg(-14);
                Vec4f lightRot = renderMatrix.TransformVector(lightPos);
                double pad = GuiElement.scaled(GuiElementItemSlotGridBase.unscaledSlotPadding);
                capi.Render.CurrentActiveShader.Uniform("lightPosition", lightRot.X, lightRot.Y, lightRot.Z);

                previewBounds.CalcWorldBounds();
                capi.Render.PushScissor(previewBounds);
                scissorPushed = true;

                double posX = previewBounds.renderX + pad
                    - GuiElement.scaled(195) * previewZoom
                    + GuiElement.scaled(115 * (1 - previewZoom));
                double posY = previewBounds.renderY + pad + GuiElement.scaled(10 * (1 - previewZoom));
                double posZ = GuiElement.scaled(230);
                float size = (float)GuiElement.scaled(330 * previewZoom);
                capi.Render.RenderEntityToGui(deltaTime, entity, posX, posY, posZ, yaw, size, ColorUtil.WhiteArgb);
            }
            catch (Exception) { /* La personalización sigue operativa aunque el render 3D falle. */ }
            finally
            {
                if (scissorPushed)
                {
                    try { capi.Render.PopScissor(); } catch (Exception) { }
                }
                if (matrixPushed)
                {
                    try
                    {
                        capi.Render.CurrentActiveShader.Uniform("lightPosition", GameMath.ONEOVERROOT2, -GameMath.ONEOVERROOT2, 0f);
                    }
                    catch (Exception) { }
                    try { capi.Render.GlPopMatrix(); } catch (Exception) { }
                }
            }
        }

        public override void OnMouseDown(MouseEvent args)
        {
            base.OnMouseDown(args);
            rotateCharacter = previewBounds != null && previewBounds.PointInside(args.X, args.Y);
        }

        public override void OnMouseUp(MouseEvent args)
        {
            base.OnMouseUp(args);
            rotateCharacter = false;
        }

        public override void OnMouseMove(MouseEvent args)
        {
            base.OnMouseMove(args);
            if (rotateCharacter) yaw -= args.DeltaX / 100f;
        }

        public override void OnMouseWheel(MouseWheelEventArgs args)
        {
            base.OnMouseWheel(args);
            if (previewBounds != null && previewBounds.PointInside(capi.Input.MouseX, capi.Input.MouseY))
                previewZoom = GameMath.Clamp(previewZoom + args.deltaPrecise / 10f, 0.55f, 1.1f);
        }

        bool OnConfirm()
        {
            if (entity == null || sendRequest == null) return true;
            var parts = new string[choices.Count];
            var variants = new string[choices.Count];
            for (int i = 0; i < choices.Count; i++)
            {
                parts[i] = choices[i].Code;
                variants[i] = choices[i].Variants[choices[i].Index];
            }

            confirmed = true;
            sendRequest(this, new CompanionAppearancePacket
            {
                EntityId = entity.EntityId,
                Name = CompanionAppearance.SanitizeName(draftName),
                PartCodes = parts,
                VariantCodes = variants
            });
            TryClose();
            return true;
        }

        void OnCancel() { TryClose(); }

        public override void OnGuiOpened()
        {
            base.OnGuiOpened();
            if (entity?.Properties?.Client?.Renderer is EntityShapeRenderer renderer)
                renderer.TesselateShape();
        }

        public override void OnGuiClosed()
        {
            if (!confirmed) Restore();
            base.OnGuiClosed();
        }

        public void HandleServerResult(bool accepted)
        {
            if (accepted) return;
            confirmed = false;
            Restore();
        }

        void Restore()
        {
            EntityBehaviorExtraSkinnable skin = entity?.GetBehavior<EntityBehaviorExtraSkinnable>();
            if (skin == null) return;
            for (int i = 0; i < originalCodes.Length; i++)
                skin.selectSkinPart(originalCodes[i], originalVariants[i], retesselateShape: true, playVoice: false);
        }
    }
}
