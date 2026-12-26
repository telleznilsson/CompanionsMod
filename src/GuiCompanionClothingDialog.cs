using System;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>Vestidor del acompañante: usa el inventario vanilla seraphinventory existente.</summary>
    public class GuiCompanionClothingDialog : GuiDialog
    {
        readonly Entity entity;
        readonly InventoryBase inventory;
        readonly Action<Entity> returnToManage;
        ElementBounds previewBounds;
        bool serverCloseRequested;
        bool rotateCharacter;
        float yaw = -GameMath.PIHALF + 0.3f;
        float previewZoom = 0.72f;
        readonly Vec4f lightPos = new Vec4f(-1, -1, 0, 0).NormalizeXYZ();
        readonly Matrixf renderMatrix = new Matrixf();

        static readonly EnumCharacterDressType[] DressTypes =
        {
            EnumCharacterDressType.Head,
            EnumCharacterDressType.Shoulder,
            EnumCharacterDressType.UpperBody,
            EnumCharacterDressType.UpperBodyOver,
            EnumCharacterDressType.LowerBody,
            EnumCharacterDressType.Foot,
            EnumCharacterDressType.Hand,
            EnumCharacterDressType.Neck,
            EnumCharacterDressType.Emblem,
            EnumCharacterDressType.Face,
            EnumCharacterDressType.Waist,
            EnumCharacterDressType.Arm
        };

        public long EntityId => entity?.EntityId ?? 0L;
        public override string ToggleKeyCombinationCode => null;
        public override bool PrefersUngrabbedMouse => true;
        public override double DrawOrder => 0.2;

        public GuiCompanionClothingDialog(ICoreClientAPI capi, Entity entity, InventoryBase inventory,
            Action<Entity> returnToManage) : base(capi)
        {
            this.entity = entity;
            this.inventory = inventory;
            this.returnToManage = returnToManage;
            Compose();
        }

        void Compose()
        {
            const int width = 800;
            const int height = 460;
            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
            ElementBounds bgBounds = ElementBounds.Fixed(0, 0, width, height);
            previewBounds = ElementBounds.Fixed(270, 70, 270, 330).WithParent(bgBounds);
            ElementBounds leftTitle = ElementBounds.Fixed(24, 48, 210, 22);
            ElementBounds rightTitle = ElementBounds.Fixed(580, 48, 150, 22);
            ElementBounds previewTitle = ElementBounds.Fixed(270, 48, 270, 22);
            ElementBounds info = ElementBounds.Fixed(30, 420, 740, 26);

            var composer = capi.Gui
                .CreateCompo("companionsmod-clothing", dialogBounds)
                .AddShadedDialogBG(bgBounds)
                .AddDialogTitleBar(Lang.Get("companionsmod:dlg-clothing-title"), () => TryClose())
                .BeginChildElements(bgBounds)
                    .AddInset(previewBounds, 2)
                    .AddStaticText(Lang.Get("companionsmod:dlg-clothing-left"), CairoFont.WhiteSmallText(), leftTitle)
                    .AddStaticText(Lang.Get("companionsmod:dlg-clothing-right"), CairoFont.WhiteSmallText(), rightTitle)
                    .AddStaticText(Lang.Get("companionsmod:appearance-preview"), CairoFont.WhiteSmallText(), previewTitle)
                    .AddStaticText(Lang.Get("companionsmod:dlg-clothing-info"), CairoFont.WhiteDetailText(), info);

            // Disposición tipo paper-doll: seis ranuras a cada lado del modelo.
            for (int i = 0; i < DressTypes.Length; i++)
            {
                EnumCharacterDressType type = DressTypes[i];
                int slot = (int)type;
                if (inventory == null || slot < 0 || slot >= inventory.Count) continue;
                bool left = i < 6;
                int row = left ? i : i - 6;
                double labelX = left ? 24 : 580;
                // Solo se desplaza la columna de ranuras derecha: queda más cerca de
                // sus etiquetas sin alterar la cuadrícula de prendas de la izquierda.
                double slotX = left ? 178 : 690;
                double y = 76 + row * 54;
                double labelWidth = left ? 145 : 95;
                string key = "dress-slot-" + slot;
                composer
                    .AddStaticText(Lang.Get("companionsmod:dress-slot-" + type.ToString().ToLowerInvariant()),
                        CairoFont.WhiteSmallText(), ElementBounds.Fixed(labelX, y + 12, labelWidth, 24))
                    .AddItemSlotGrid(inventory, SendInvPacket, 1, new int[] { slot },
                        ElementStdBounds.SlotGrid(EnumDialogArea.None, slotX, y, 1, 1), key);
            }

            SingleComposer = composer.EndChildElements().Compose();
        }

        public override void OnRenderGUI(float deltaTime)
        {
            base.OnRenderGUI(deltaTime);
            if (!IsOpened() || entity == null || !entity.Alive || previewBounds == null) return;

            bool matrixPushed = false;
            bool scissorPushed = false;
            try
            {
                // Mismo flujo de renderizado que la pantalla vanilla de creación de personaje.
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
            catch (Exception) { /* El diálogo y sus ranuras siguen utilizables si falla el render 3D. */ }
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

        void SendInvPacket(object packet)
        {
            capi.Network.SendPacketClient(packet);
        }

        public override void OnGuiOpened()
        {
            base.OnGuiOpened();
            if (entity?.Properties?.Client?.Renderer is EntityShapeRenderer renderer)
                renderer.TesselateShape();
            if (inventory != null && !capi.World.Player.InventoryManager.OpenedInventories.Contains(inventory))
                capi.World.Player.InventoryManager.OpenInventory(inventory);
        }

        public bool CloseFromServer(long entityId)
        {
            if (inventory == null || entity == null || entity.EntityId != entityId || !IsOpened()) return false;
            serverCloseRequested = true;
            TryClose();
            if (IsOpened())
            {
                serverCloseRequested = false;
                return false;
            }
            return true;
        }

        public override void OnGuiClosed()
        {
            foreach (string key in new[]
            {
                "dress-slot-0", "dress-slot-1", "dress-slot-2", "dress-slot-3", "dress-slot-4", "dress-slot-5",
                "dress-slot-6", "dress-slot-7", "dress-slot-8", "dress-slot-9", "dress-slot-10", "dress-slot-11"
            }) SingleComposer?.GetSlotGrid(key)?.OnGuiClosed(capi);

            if (inventory != null)
            {
                if (serverCloseRequested)
                    capi.World.Player.InventoryManager.CloseInventory(inventory);
                else
                    capi.World.Player.InventoryManager.CloseInventoryAndSync(inventory);
            }

            bool returnToMain = !serverCloseRequested;
            serverCloseRequested = false;
            base.OnGuiClosed();
            if (returnToMain && entity != null)
                capi.Event.RegisterCallback(dt => returnToManage?.Invoke(entity), 180);
        }
    }
}
