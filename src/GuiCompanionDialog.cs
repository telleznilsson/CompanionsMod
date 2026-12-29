using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;

namespace CompanionsMod
{
    /// <summary>
    /// Sin inventario (inv == null): ventana de contratación.
    /// Con inventario: ventana de gestión (función, cofre, cama y ranuras de equipo).
    /// </summary>
    public class GuiCompanionDialog : GuiDialog
    {
        readonly Entity entity;
        readonly IClientNetworkChannel channel;
        readonly InventoryGeneric inv;
        bool refreshQueued;
        bool serverCloseRequested;
        long healthListenerId;
        bool showWorkConfig;
        CompanionRole selectedWorkRole;
        CompanionGuardianMode selectedGuardianMode;
        bool selectedRecollectionCloseDefense;
        int selectedWorkRadius = 15;

        public long EntityId => entity?.EntityId ?? 0L;
        public bool IsHireDialog => inv == null;

        public override string ToggleKeyCombinationCode => null;
        public override bool PrefersUngrabbedMouse => true;

        public GuiCompanionDialog(ICoreClientAPI capi, Entity entity, IClientNetworkChannel channel, InventoryGeneric inv) : base(capi)
        {
            this.entity = entity;
            this.channel = channel;
            this.inv = inv;
            if (inv == null) ComposeHire(); else ComposeManage();
        }

        // ---------------- Contratación ----------------
        void ComposeHire()
        {
            string status = Lang.Get("companionsmod:dlg-status-free", EntityBehaviorCompanion.HireCostGears);

            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
            ElementBounds bgBounds = ElementStdBounds.DialogBackground().WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bgBounds.BothSizing = ElementSizing.FitToChildren;

            ElementBounds textBounds = ElementBounds.Fixed(0, 30, 400, 62);
            ElementBounds hireBounds = ElementBounds.Fixed(0, 100, 400, 30);

            var composer = capi.Gui
                .CreateCompo("companionsmod-hire", dialogBounds)
                .AddShadedDialogBG(bgBounds)
                .AddDialogTitleBar(Lang.Get("companionsmod:dlg-title"), () => TryClose())
                .BeginChildElements(bgBounds)
                    .AddStaticText(status, CairoFont.WhiteSmallText(), textBounds)
                    .AddSmallButton(Lang.Get("companionsmod:dlg-hire", EntityBehaviorCompanion.HireCostGears),
                        () => Send(CompanionAction.Hire, 0), hireBounds);

            SingleComposer = composer.EndChildElements().Compose();
        }

        bool OpenAppearance()
        {
            if (CompanionAppearance.IsLocked(entity)) return true;
            capi.ModLoader.GetModSystem<CompanionsModSystem>()?.OpenAppearanceDialog(entity);
            return true;
        }

        bool OpenClothing()
        {
            CompanionsModSystem system = capi.ModLoader.GetModSystem<CompanionsModSystem>();
            TryClose();
            capi.Event.RegisterCallback(dt => system?.RequestOpenDress(entity), 180);
            return true;
        }

        // ---------------- Gestión + inventario ----------------
        static readonly int[] HotbarSlots = { 0, 1, 2, 3, 4 };
        static readonly int[] ArmorSlots = { CompanionGear.Armor1, CompanionGear.Armor2, CompanionGear.Armor3 };
        static readonly int[] BackpackSlots = { CompanionGear.BackpackStart, CompanionGear.BackpackStart + 1, CompanionGear.BackpackStart + 2, CompanionGear.BackpackStart + 3 };
        static readonly int[] FoodSlots = { CompanionGear.FoodStart, CompanionGear.FoodStart + 1, CompanionGear.FoodStart + 2, CompanionGear.FoodStart + 3 };
        static readonly int[] HealSlots = { CompanionGear.HealStart, CompanionGear.HealStart + 1, CompanionGear.HealStart + 2 };
        static readonly int[] BowSlots = { CompanionGear.BowSlot };
        static readonly int[] ArrowSlots = { CompanionGear.ArrowStart, CompanionGear.ArrowStart + 1, CompanionGear.ArrowStart + 2, CompanionGear.ArrowStart + 3 };
        static readonly int[] OffhandSlots = { CompanionGear.OffhandSlot };

        static int[] Range(int start, int count)
        {
            var ids = new int[count];
            for (int i = 0; i < count; i++) ids[i] = start + i;
            return ids;
        }

        void GetHealth(out float cur, out float max)
        {
            ITreeAttribute h = entity.WatchedAttributes.GetTreeAttribute("health");
            cur = h?.GetFloat("currenthealth", 0f) ?? 0f;
            max = System.Math.Max(h?.GetFloat("maxhealth", 0f) ?? 0f, h?.GetFloat("basemaxhealth", 0f) ?? 0f);
            if (max <= 0) max = 15f;
        }

        float GetSat()
        {
            return entity.WatchedAttributes.GetFloat("companion:sat", EntityBehaviorCompanion.MaxSaturation * 0.8f);
        }

        /// <summary>Ranuras donde puede llevar herramientas/armas: herramienta, arma y la mochila usable.</summary>
        System.Collections.Generic.IEnumerable<ItemSlot> CarriedSlots()
        {
            for (int i = 0; i < CompanionGear.HotbarCount; i++) yield return inv[CompanionGear.HotbarStart + i];
            int cap = CompanionGear.StorageCapacity(inv);
            for (int i = 0; i < cap; i++) yield return inv[CompanionGear.StorageStart + i];
        }

        bool HasTool(params EnumTool[] tools)
        {
            foreach (ItemSlot sl in CarriedSlots())
            {
                EnumTool? t = CompanionCompat.ToolOf(sl.Itemstack?.Collectible, sl);
                if (t != null && System.Array.IndexOf(tools, t.Value) >= 0) return true;
            }
            return false;
        }

        bool HasWeapon()
        {
            ItemStack bow = inv[CompanionGear.BowSlot].Itemstack;
            if (CompanionGear.IsBowItem(bow?.Collectible) && CompanionCompat.IsUsable(bow)) return true;

            foreach (ItemSlot sl in CarriedSlots())
            {
                ItemStack st = sl.Itemstack;
                if (st?.Collectible != null && CompanionCompat.AttackPower(st) > 0.5f) return true;
            }
            return false;
        }

        bool HasFoodAnywhere()
        {
            for (int i = 0; i < CompanionGear.FoodCount; i++)
                if (CompanionGear.IsFoodItem(inv[CompanionGear.FoodStart + i].Itemstack?.Collectible)) return true;
            int cap = CompanionGear.StorageCapacity(inv);
            for (int i = 0; i < cap; i++)
                if (CompanionGear.IsFoodItem(inv[CompanionGear.StorageStart + i].Itemstack?.Collectible)) return true;
            return false;
        }

        /// <summary>Lo que falta para que pueda trabajar (se recalcula en vivo).</summary>
        string GetWarn()
        {
            var b = entity.GetBehavior<EntityBehaviorCompanion>();
            if (b == null) return " ";

            string warn = "";
            if (b.Role == CompanionRole.None) warn = Lang.Get("companionsmod:dlg-warn-role");
            else if (b.Role == CompanionRole.Lumberjack && !HasTool(EnumTool.Axe))
                warn = Lang.Get("companionsmod:dlg-warn-axe");
            else if (b.Role == CompanionRole.Harvester
                && !HasTool(EnumTool.Knife, EnumTool.Scythe)) warn = Lang.Get("companionsmod:dlg-warn-grass-tool");
            else if (b.Role == CompanionRole.Guardian && !HasWeapon()) warn = Lang.Get("companionsmod:dlg-warn-weapon");
            else if (GetSat() < EntityBehaviorCompanion.MaxSaturation * 0.4f && !HasFoodAnywhere()) warn = Lang.Get("companionsmod:dlg-warn-food");
            else if (b.Order == CompanionOrder.Pause) warn = Lang.Get("companionsmod:dlg-warn-paused");
            return warn.Length == 0 ? " " : warn;
        }

        void ComposeManage()
        {
            if (showWorkConfig)
            {
                ComposeWorkConfig();
                return;
            }

            var b = entity.GetBehavior<EntityBehaviorCompanion>();

            double remaining = System.Math.Max(0, b.HiredUntilDays - capi.World.Calendar.TotalDays);
            string roleName = Lang.Get("companionsmod:role-" + b.Role.ToString().ToLowerInvariant());
            string orderName = Lang.Get("companionsmod:state-" + b.Order.ToString().ToLowerInvariant());

            string status = Lang.Get("companionsmod:dlg-line-role", roleName)
                + "   " + Lang.Get("companionsmod:dlg-line-state", orderName)
                + "\n" + Lang.Get("companionsmod:dlg-line-days", (int)remaining)
                + "\n" + Lang.Get("companionsmod:dlg-chest") + ": " + Lang.Get(b.StoragePos != null ? "companionsmod:yes" : "companionsmod:no")
                + "   " + Lang.Get("companionsmod:dlg-bed") + ": " + Lang.Get(b.BedPos != null ? "companionsmod:yes" : "companionsmod:no")
                + "   " + Lang.Get("companionsmod:dlg-home") + ": " + Lang.Get(b.HomePos != null ? "companionsmod:yes" : "companionsmod:no");

            string title = Lang.Get("companionsmod:dlg-title");
            string name = entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName;
            if (!string.IsNullOrEmpty(name)) title += ": " + name;

            GetHealth(out float hp, out float hpMax);
            float sat = GetSat();
            float satMax = EntityBehaviorCompanion.MaxSaturation;
            int extra = System.Math.Max(CompanionGear.BagQuantity(inv), System.Math.Max(0, CompanionGear.StorageCapacity(inv) - CompanionGear.StorageBase));

            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
            ElementBounds bgBounds = ElementStdBounds.DialogBackground().WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bgBounds.BothSizing = ElementSizing.FitToChildren;

            // ---------- columna izquierda: estado, órdenes y equipo ----------
            ElementBounds textBounds = ElementBounds.Fixed(0, 30, 420, 66);
            ElementBounds hpBar = ElementBounds.Fixed(0, 100, 205, 14);
            ElementBounds hpText = ElementBounds.Fixed(0, 116, 205, 20);
            ElementBounds satBar = ElementBounds.Fixed(215, 100, 205, 14);
            ElementBounds satText = ElementBounds.Fixed(215, 116, 205, 20);
            ElementBounds warnBounds = ElementBounds.Fixed(0, 138, 420, 20);
            ElementBounds orderLabel = ElementBounds.Fixed(0, 164, 420, 20);
            ElementBounds o1 = ElementBounds.Fixed(0, 186, 136, 30);
            ElementBounds o2 = ElementBounds.Fixed(142, 186, 136, 30);
            ElementBounds o3 = ElementBounds.Fixed(284, 186, 136, 30);
            ElementBounds mountBounds = ElementBounds.Fixed(0, 222, 420, 30);
            ElementBounds roleLabel = ElementBounds.Fixed(0, 262, 420, 20);
            ElementBounds r1 = ElementBounds.Fixed(0, 284, 136, 30);
            ElementBounds r2 = ElementBounds.Fixed(142, 284, 136, 30);
            ElementBounds r3 = ElementBounds.Fixed(284, 284, 136, 30);
            ElementBounds c1 = ElementBounds.Fixed(0, 324, 207, 30);
            ElementBounds c2 = ElementBounds.Fixed(213, 324, 207, 30);
            ElementBounds c3 = ElementBounds.Fixed(0, 360, 420, 30);

            ElementBounds clothingButton = ElementBounds.Fixed(0, 396, 207, 30);
            ElementBounds appearanceButton = ElementBounds.Fixed(213, 396, 207, 30);
            ElementBounds eqTitle = ElementBounds.Fixed(0, 438, 238, 20);
            ElementBounds armorTitle = ElementBounds.Fixed(270, 438, 150, 20);
            ElementBounds eqGrid = ElementStdBounds.SlotGrid(EnumDialogArea.None, 0, 460, 5, 1);
            ElementBounds armorGrid = ElementStdBounds.SlotGrid(EnumDialogArea.None, 270, 460, 3, 1);

            // ---------- consumibles y arquería: se trasladan a la zona libre derecha ----------
            // La ventana conserva la altura del diseño de cuatro mochilas. El espacio
            // adicional se recorre dentro de un clip, nunca empuja el resto del panel.
            int extraRows = extra > 0 ? (extra + 5) / 6 : 0;
            int visibleExtraRows = System.Math.Min(4, extraRows);
            double lowerPanelY = 134 + 4 * 48 + 12;

            ElementBounds foodTitle = ElementBounds.Fixed(470, lowerPanelY, 190, 20);
            ElementBounds healTitle = ElementBounds.Fixed(694, lowerPanelY, 144, 20);
            ElementBounds foodGrid = ElementStdBounds.SlotGrid(EnumDialogArea.None, 470, lowerPanelY + 22, 4, 1);
            // El borde derecho de las tres ranuras de curación coincide con el de la columna de mochilas.
            ElementBounds healGrid = ElementStdBounds.SlotGrid(EnumDialogArea.None, 694, lowerPanelY + 22, 3, 1);
            // Arco, flechas y segunda mano quedan en una fila compacta bajo los consumibles.
            ElementBounds bowTitle = ElementBounds.Fixed(470, lowerPanelY + 80, 80, 20);
            ElementBounds arrowsTitle = ElementBounds.Fixed(560, lowerPanelY + 80, 170, 20);
            ElementBounds offhandTitle = ElementBounds.Fixed(760, lowerPanelY + 80, 108, 20);
            ElementBounds bowGrid = ElementStdBounds.SlotGrid(EnumDialogArea.None, 470, lowerPanelY + 102, 1, 1);
            ElementBounds arrowsGrid = ElementStdBounds.SlotGrid(EnumDialogArea.None, 560, lowerPanelY + 102, 4, 1);
            // La segunda mano comparte el borde derecho de curación y mochilas.
            ElementBounds offhandGrid = ElementStdBounds.SlotGrid(EnumDialogArea.None, 790, lowerPanelY + 102, 1, 1);
            // Ayuda breve centrada bajo las ranuras; deja margen suficiente en la parte inferior.
            ElementBounds hint = ElementBounds.Fixed(470, lowerPanelY + 164, 398, 80);

            // ---------- columna derecha: botín, ampliación y cuatro mochilas equipables ----------
            ElementBounds storageTitle = ElementBounds.Fixed(470, 30, 280, 20);
            ElementBounds storageGrid = ElementStdBounds.SlotGrid(EnumDialogArea.None, 470, 52, 6, 1);
            // Las cuatro mochilas equipables se apilan en una sola columna vertical (1 x 4).
            // Se conserva el borde derecho compacto y el panel inferior respeta toda esta altura.
            // La columna queda alineada con la primera fila del inventario ampliado;
            // el título compacto y el resto del panel limitan el borde derecho.
            ElementBounds backpacksTitle = ElementBounds.Fixed(782, 112, 64, 20);
            ElementBounds backpacksGrid = ElementStdBounds.SlotGrid(EnumDialogArea.None, 790, 134, 1, 4);
            // GridLayoutFix2: el slider ocupa la franja izquierda; la cuadrícula
            // empieza 20 px más a la derecha y su borde termina antes de la línea
            // divisoria derecha. El clip incluye el margen del slider y toda la grilla.
            ElementBounds extraTitle = ElementBounds.Fixed(470, 112, 288, 20);
            ElementBounds extraGrid = ElementStdBounds.SlotGrid(EnumDialogArea.None, 470, 134, 6,
                visibleExtraRows > 0 ? visibleExtraRows : 1);
            // El origen local X=20 alinea las ranuras con X=470 dentro del clip X=450.
            ElementBounds extraScrollGridBounds = ElementStdBounds.SlotGrid(EnumDialogArea.None, 20, 0, 6,
                System.Math.Max(4, extraRows));
            // Límite derecho X=766: deja 8 px libres tras la grilla de 288 px.
            ElementBounds extraClipBounds = ElementBounds.Fixed(450, 134, 316, 4 * 48);
            // Slider dentro de la franja izquierda del clip, separado 4 px de la grilla.
            ElementBounds extraScrollbarBounds = ElementBounds.Fixed(450, 134, 16, 4 * 48);

            var compo = capi.Gui
                .CreateCompo("companionsmod-manage", dialogBounds)
                .AddShadedDialogBG(bgBounds)
                .AddDialogTitleBar(title, () => TryClose())
                .BeginChildElements(bgBounds)
                    .AddStaticText(status, CairoFont.WhiteSmallText(), textBounds)
                    .AddStatbar(hpBar, new double[] { 0.85, 0.2, 0.2, 1 }, "hpbar")
                    .AddDynamicText(Lang.Get("companionsmod:dlg-hp", hp.ToString("0.0"), hpMax.ToString("0.0")), CairoFont.WhiteSmallText(), hpText, "hptext")
                    .AddStatbar(satBar, new double[] { 0.65, 0.7, 0.15, 1 }, "satbar")
                    .AddDynamicText(Lang.Get("companionsmod:dlg-sat", sat.ToString("0"), satMax.ToString("0")), CairoFont.WhiteSmallText(), satText, "sattext")
                    .AddDynamicText(GetWarn(), CairoFont.WhiteSmallText().WithColor(new double[] { 1, 0.75, 0.2, 1 }), warnBounds, "warntext")
                    .AddStaticText(Lang.Get("companionsmod:dlg-order-label"), CairoFont.WhiteSmallText(), orderLabel)
                    .AddSmallButton(Lang.Get("companionsmod:order-work"), () => Order(CompanionOrder.Work), o1)
                    .AddSmallButton(Lang.Get("companionsmod:order-pause"), () => Order(CompanionOrder.Pause), o2)
                    .AddSmallButton(Lang.Get("companionsmod:order-follow"), () => Order(CompanionOrder.Follow), o3)
                    .AddSmallButton((entity as EntityAgent)?.MountedOn != null
                            ? Lang.Get("companionsmod:dlg-dismount")
                            : Lang.Get("companionsmod:dlg-mount"),
                        () => ToggleMount(), mountBounds)
                    .AddStaticText(Lang.Get("companionsmod:dlg-role-label"), CairoFont.WhiteSmallText(), roleLabel)
                    .AddSmallButton(Lang.Get("companionsmod:role-harvester"),
                        () => OpenWorkConfig(CompanionRole.Harvester), r1)
                    .AddSmallButton(Lang.Get("companionsmod:role-lumberjack"),
                        () => OpenWorkConfig(CompanionRole.Lumberjack), r2)
                    .AddSmallButton(Lang.Get("companionsmod:role-guardian"),
                        () => OpenWorkConfig(CompanionRole.Guardian), r3)
                    .AddSmallButton(Lang.Get("companionsmod:dlg-assign-chest"),
                        () => Send(CompanionAction.AssignStorage, 0), c1)
                    .AddSmallButton(Lang.Get("companionsmod:dlg-assign-bed"),
                        () => Stay(CompanionAction.AssignBed, 0), c2)
                    .AddSmallButton(Lang.Get("companionsmod:dlg-assign-home"),
                        () => Stay(CompanionAction.SetHome, 0), c3)
                    .AddSmallButton(Lang.Get("companionsmod:dlg-clothing"), OpenClothing, clothingButton)
                    .AddStaticText(Lang.Get("companionsmod:dlg-eq-title"), CairoFont.WhiteSmallText(), eqTitle)
                    .AddStaticText(Lang.Get("companionsmod:dlg-armor-title"), CairoFont.WhiteSmallText(), armorTitle)
                    .AddItemSlotGrid(inv, SendInvPacket, 5, HotbarSlots, eqGrid, "eqslots")
                    .AddItemSlotGrid(inv, SendInvPacket, 3, ArmorSlots, armorGrid, "armorslots")
                    .AddStaticText(Lang.Get("companionsmod:dlg-food-title"), CairoFont.WhiteSmallText(), foodTitle)
                    .AddStaticText(Lang.Get("companionsmod:dlg-heal-title"), CairoFont.WhiteSmallText(), healTitle)
                    .AddItemSlotGrid(inv, SendInvPacket, 4, FoodSlots, foodGrid, "foodslots")
                    .AddItemSlotGrid(inv, SendInvPacket, 3, HealSlots, healGrid, "healslots")
                    .AddStaticText(Lang.Get("companionsmod:dlg-bow-title"), CairoFont.WhiteSmallText(), bowTitle)
                    .AddStaticText(Lang.Get("companionsmod:dlg-arrows-title"), CairoFont.WhiteSmallText(), arrowsTitle)
                    .AddStaticText(Lang.Get("companionsmod:dlg-offhand-title"), CairoFont.WhiteSmallText().WithFontSize(12).WithOrientation(EnumTextOrientation.Center), offhandTitle)
                    .AddItemSlotGrid(inv, SendInvPacket, 1, BowSlots, bowGrid, "bowslots")
                    .AddItemSlotGrid(inv, SendInvPacket, 4, ArrowSlots, arrowsGrid, "arrowslots")
                    .AddItemSlotGrid(inv, SendInvPacket, 1, OffhandSlots, offhandGrid, "offhandslot")
                    .AddStaticText(Lang.Get("companionsmod:dlg-gear-hint"),
                        CairoFont.WhiteDetailText().WithOrientation(EnumTextOrientation.Center), hint)
                    .AddStaticText(Lang.Get("companionsmod:dlg-bag-title", CompanionGear.StorageBase), CairoFont.WhiteSmallText(), storageTitle)
                    .AddItemSlotGrid(inv, SendInvPacket, 6, Range(CompanionGear.StorageStart, CompanionGear.StorageBase), storageGrid, "storageslots")
                    .AddStaticText(Lang.Get("companionsmod:dlg-bagslot-title"), CairoFont.WhiteSmallText().WithFontSize(12).WithOrientation(EnumTextOrientation.Center), backpacksTitle)
                    .AddItemSlotGrid(inv, SendInvPacket, 1, BackpackSlots, backpacksGrid, "backpackslots");

            if (!CompanionAppearance.IsLocked(entity))
            {
                compo = compo.AddSmallButton(Lang.Get("companionsmod:dlg-appearance-reopen"),
                    OpenAppearance, appearanceButton);
            }

            bool needsExtraScrollbar = extraRows > 4;
            if (extra > 0)
            {
                compo = compo
                    .AddStaticText(Lang.Get("companionsmod:dlg-extra-title", extra), CairoFont.WhiteSmallText(), extraTitle);

                if (needsExtraScrollbar)
                {
                    // Usar AddItemSlotGrid directamente dentro de BeginClip. Es la
                    // misma ruta que usa Vintage Story para inventarios desplazables;
                    // así el grid se compone, dibuja y recibe clics como cualquier grid.
                    compo = compo
                        .BeginClip(extraClipBounds)
                            .AddItemSlotGrid(inv, SendInvPacket, 6,
                                Range(CompanionGear.StorageStart + CompanionGear.StorageBase, extra),
                                extraScrollGridBounds, "extraslots")
                        .EndClip()
                        .AddVerticalScrollbar(OnExtraStorageScroll, extraScrollbarBounds, "extra-storage-scrollbar");
                }
                else
                {
                    compo = compo.AddItemSlotGrid(inv, SendInvPacket, 6,
                        Range(CompanionGear.StorageStart + CompanionGear.StorageBase, extra), extraGrid, "extraslots");
                }
            }

            SingleComposer = compo.EndChildElements();
            SingleComposer.Compose();
            if (needsExtraScrollbar)
            {
                // La altura real proviene del bounds del grid completo, no de un
                // contenedor manual que no participaba en la composición normal.
                SingleComposer.GetScrollbar("extra-storage-scrollbar").SetHeights(
                    (float)extraClipBounds.fixedHeight,
                    (float)(extraScrollGridBounds.fixedHeight + GuiElementItemSlotGrid.unscaledSlotPadding));
            }
            SingleComposer.GetStatbar("hpbar")?.SetValues(hp, 0, hpMax);
            SingleComposer.GetStatbar("satbar")?.SetValues(sat, 0, satMax);
        }

        void OnExtraStorageScroll(float value)
        {
            var grid = SingleComposer?.GetSlotGrid("extraslots");
            if (grid == null) return;

            // El grid está dentro del clip: se desplaza en coordenadas locales.
            ElementBounds bounds = grid.Bounds;
            bounds.fixedY = -value;
            bounds.CalcWorldBounds();
        }

        bool OpenWorkConfig(CompanionRole role)
        {
            var b = entity.GetBehavior<EntityBehaviorCompanion>();
            if (b == null) return true;
            selectedWorkRole = role;
            selectedGuardianMode = b.GuardianMode;
            selectedRecollectionCloseDefense = b.RecollectionCloseDefense;
            selectedWorkRadius = role == CompanionRole.Lumberjack ? b.LumberjackRadius
                : role == CompanionRole.Harvester ? b.HarvesterRadius : b.GuardianRadius;
            showWorkConfig = true;
            ComposeWorkConfig();
            return true;
        }


        bool SelectGuardianMode(CompanionGuardianMode mode)
        {
            selectedGuardianMode = mode;
            ComposeWorkConfig();
            return true;
        }

        bool ToggleRecollectionCloseDefense()
        {
            selectedRecollectionCloseDefense = !selectedRecollectionCloseDefense;
            ComposeWorkConfig();
            return true;
        }

        bool SelectWorkRadius(int radius)
        {
            selectedWorkRadius = radius;
            ComposeWorkConfig();
            return true;
        }

        bool BackToManage()
        {
            showWorkConfig = false;
            ComposeManage();
            return true;
        }

        bool ApplyWorkConfig()
        {
            channel.SendPacket(new CompanionActionPacket
            {
                EntityId = entity.EntityId,
                Action = (int)CompanionAction.SetWorkConfig,
                Role = (int)selectedWorkRole,
                Option = selectedWorkRole == CompanionRole.Guardian ? (int)selectedGuardianMode : 0,
                Radius = selectedWorkRadius,
                RecollectionCloseDefense = CompanionRoleRules.SupportsCloseWorkDefense(selectedWorkRole)
                    && selectedRecollectionCloseDefense
            });
            showWorkConfig = false;
            QueueRefresh(350);
            return true;
        }

        void ComposeWorkConfig()
        {
            string roleName = Lang.Get("companionsmod:role-" + selectedWorkRole.ToString().ToLowerInvariant());
            bool lumberjack = selectedWorkRole == CompanionRole.Lumberjack;
            bool harvester = selectedWorkRole == CompanionRole.Harvester;
            bool guardian = selectedWorkRole == CompanionRole.Guardian;
            bool guardianGuardMode = !guardian || selectedGuardianMode == CompanionGuardianMode.Guard;

            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
            ElementBounds bgBounds = ElementStdBounds.DialogBackground().WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bgBounds.BothSizing = ElementSizing.FitToChildren;

            ElementBounds intro = ElementBounds.Fixed(0, 30, 440, 42);
            ElementBounds modeLabel = ElementBounds.Fixed(0, 78, 440, 22);
            ElementBounds modeA = ElementBounds.Fixed(6, 102, 214, 32);
            ElementBounds modeB = ElementBounds.Fixed(226, 102, 208, 32);
            ElementBounds modeC = ElementBounds.Fixed(6, 138, 214, 32);
            ElementBounds modeD = ElementBounds.Fixed(226, 138, 208, 32);
            ElementBounds modeE = ElementBounds.Fixed(6, 174, 214, 32);

            double radiusLabelY = harvester || lumberjack ? 112 : guardian ? 150 : 78;
            double radiusButtonY = harvester || lumberjack ? 138 : guardian ? 176 : 104;
            double summaryY = harvester || lumberjack ? 182 : guardian ? 220 : 148;
            double defenseY = harvester || lumberjack ? 214 : 0;
            double actionY = harvester || lumberjack ? 250 : guardian ? 258 : 188;
            if (guardian && !guardianGuardMode) { summaryY = 150; actionY = 188; }

            ElementBounds radiusLabel = ElementBounds.Fixed(0, radiusLabelY, 440, 22);
            ElementBounds radiusA = ElementBounds.Fixed(6, radiusButtonY, 136, 34);
            ElementBounds radiusB = ElementBounds.Fixed(152, radiusButtonY, 136, 34);
            ElementBounds radiusC = ElementBounds.Fixed(298, radiusButtonY, 136, 34);
            ElementBounds summary = ElementBounds.Fixed(0, summaryY, 440, 28);
            ElementBounds defense = ElementBounds.Fixed(6, defenseY, 428, 32);
            ElementBounds apply = ElementBounds.Fixed(0, actionY, 214, 34);
            ElementBounds back = ElementBounds.Fixed(226, actionY, 214, 34);

            string title = Lang.Get("companionsmod:dlg-work-config-title", roleName);
            string introText = Lang.Get("companionsmod:dlg-work-config-intro");
            string modeTree = Lang.Get("companionsmod:lumberjack-task-trees");
            string modeGuard = (selectedGuardianMode == CompanionGuardianMode.Guard ? "[X] " : "[ ] ")
                + Lang.Get("companionsmod:guardian-mode-guard");
            string modeEscort = (selectedGuardianMode == CompanionGuardianMode.Escort ? "[X] " : "[ ] ")
                + Lang.Get("companionsmod:guardian-mode-escort");

            int radius1 = harvester || lumberjack ? 10 : guardian ? 25 : 15;
            int radius2 = harvester || lumberjack ? 15 : guardian ? 40 : 23;
            int radius3 = harvester || lumberjack ? 25 : guardian ? 60 : 30;
            string r1 = (selectedWorkRadius == radius1 ? "[X] " : "[ ] ") + radius1 + " " + Lang.Get("companionsmod:dlg-blocks");
            string r2 = (selectedWorkRadius == radius2 ? "[X] " : "[ ] ") + radius2 + " " + Lang.Get("companionsmod:dlg-blocks");
            string r3 = (selectedWorkRadius == radius3 ? "[X] " : "[ ] ") + radius3 + " " + Lang.Get("companionsmod:dlg-blocks");
            string summaryText = guardian && !guardianGuardMode
                ? Lang.Get("companionsmod:dlg-guardian-escort-no-radius")
                : guardian
                    ? Lang.Get("companionsmod:dlg-guardian-radius-selected", selectedWorkRadius)
                    : Lang.Get("companionsmod:dlg-work-config-selected", selectedWorkRadius);
            string defenseText = (selectedRecollectionCloseDefense ? "[X] " : "[ ] ")
                + Lang.Get("companionsmod:dlg-recollection-close-defense");

            var compo = capi.Gui
                .CreateCompo("companionsmod-work-config", dialogBounds)
                .AddShadedDialogBG(bgBounds)
                .AddDialogTitleBar(title, () => BackToManage())
                .BeginChildElements(bgBounds)
                    .AddStaticText(introText, CairoFont.WhiteSmallText(), intro);

            if (lumberjack)
            {
                compo = compo.AddStaticText(
                    Lang.Get("companionsmod:dlg-lumberjack-task") + " " + modeTree,
                    CairoFont.WhiteSmallText(), modeLabel);
            }
            else if (harvester)
            {
                compo = compo.AddStaticText(Lang.Get("companionsmod:dlg-grass-harvesting-task"), CairoFont.WhiteSmallText(), modeLabel);
            }
            else if (guardian)
            {
                compo = compo
                    .AddStaticText(Lang.Get("companionsmod:dlg-guardian-mode"), CairoFont.WhiteSmallText(), modeLabel)
                    .AddSmallButton(modeGuard, () => SelectGuardianMode(CompanionGuardianMode.Guard), modeA)
                    .AddSmallButton(modeEscort, () => SelectGuardianMode(CompanionGuardianMode.Escort), modeB);
            }

            if (!guardian || guardianGuardMode)
            {
                compo = compo
                    .AddStaticText(Lang.Get(guardian ? "companionsmod:dlg-guardian-radius" : "companionsmod:dlg-work-radius"), CairoFont.WhiteSmallText(), radiusLabel)
                    .AddSmallButton(r1, () => SelectWorkRadius(radius1), radiusA)
                    .AddSmallButton(r2, () => SelectWorkRadius(radius2), radiusB)
                    .AddSmallButton(r3, () => SelectWorkRadius(radius3), radiusC)
                    .AddStaticText(summaryText, CairoFont.WhiteDetailText(), summary);
                if (CompanionRoleRules.SupportsCloseWorkDefense(selectedWorkRole))
                    compo = compo.AddSmallButton(defenseText, () => ToggleRecollectionCloseDefense(), defense);
            }
            else
            {
                compo = compo.AddStaticText(summaryText, CairoFont.WhiteDetailText(), summary);
            }

            compo = compo
                .AddSmallButton(Lang.Get("companionsmod:dlg-work-apply"), () => ApplyWorkConfig(), apply)
                .AddSmallButton(Lang.Get("companionsmod:dlg-work-back"), () => BackToManage(), back);

            SingleComposer = compo.EndChildElements().Compose();
        }

        /// <summary>Actualiza barras y avisos sin recomponer la ventana.</summary>
        void UpdateHealth(float dt)
        {
            if (SingleComposer == null || !IsOpened()) return;
            GetHealth(out float hp, out float hpMax);
            float sat = GetSat();
            float satMax = EntityBehaviorCompanion.MaxSaturation;
            SingleComposer.GetStatbar("hpbar")?.SetValues(hp, 0, hpMax);
            SingleComposer.GetStatbar("satbar")?.SetValues(sat, 0, satMax);
            SingleComposer.GetDynamicText("hptext")?.SetNewText(Lang.Get("companionsmod:dlg-hp", hp.ToString("0.0"), hpMax.ToString("0.0")));
            SingleComposer.GetDynamicText("sattext")?.SetNewText(Lang.Get("companionsmod:dlg-sat", sat.ToString("0"), satMax.ToString("0")));
            SingleComposer.GetDynamicText("warntext")?.SetNewText(GetWarn());
        }

        bool Order(CompanionOrder o)
        {
            return Stay(CompanionAction.SetOrder, (int)o);
        }

        bool ToggleMount()
        {
            channel.SendPacket(new CompanionActionPacket
            {
                EntityId = entity.EntityId,
                Action = (int)CompanionAction.ToggleMount,
                Role = 0
            });
            // El vínculo MountedOn llega replicado desde el servidor; dar más margen
            // que a las órdenes normales para que el texto Montar/Desmontar refleje el estado real.
            QueueRefresh(800);
            return true;
        }

        /// <summary>Envía la acción y deja la ventana abierta; se refresca sola en un momento.</summary>
        bool Stay(CompanionAction action, int param)
        {
            channel.SendPacket(new CompanionActionPacket
            {
                EntityId = entity.EntityId,
                Action = (int)action,
                Role = param
            });
            QueueRefresh(350);
            return true;
        }

        void QueueRefresh(int ms)
        {
            if (inv == null || refreshQueued) return;
            refreshQueued = true;
            capi.Event.RegisterCallback(dt =>
            {
                refreshQueued = false;
                if (IsOpened()) ComposeManage();
            }, ms);
        }

        void OnSlotModified(int slotId)
        {
            if (slotId >= CompanionGear.BackpackStart && slotId < CompanionGear.BackpackStart + CompanionGear.BackpackCount)
                QueueRefresh(250); // las mochilas cambian la capacidad visible de almacenamiento
        }

        void SendInvPacket(object packet)
        {
            capi.Network.SendPacketClient(packet);
        }

        public override void OnGuiOpened()
        {
            base.OnGuiOpened();
            if (inv != null)
            {
                capi.World.Player.InventoryManager.OpenInventory(inv);
                inv.SlotModified += OnSlotModified;
                healthListenerId = capi.Event.RegisterGameTickListener(UpdateHealth, 500);
            }
        }

        /// <summary>El servidor ya cerró esta instancia; limpiar solo el registro local, sin reenviar otro cierre.</summary>
        public bool CloseFromServer(long entityId)
        {
            if (inv == null || entity == null || entity.EntityId != entityId || !IsOpened()) return false;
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
            if (inv != null)
            {
                inv.SlotModified -= OnSlotModified;
                if (healthListenerId != 0) { capi.Event.UnregisterGameTickListener(healthListenerId); healthListenerId = 0; }
                foreach (string key in new[] { "eqslots", "armorslots", "backpackslots", "foodslots", "healslots", "bowslots", "arrowslots", "offhandslot", "storageslots", "extraslots" })
                    SingleComposer?.GetSlotGrid(key)?.OnGuiClosed(capi);
                if (serverCloseRequested)
                    capi.World.Player.InventoryManager.CloseInventory(inv);
                else
                    capi.World.Player.InventoryManager.CloseInventoryAndSync(inv);
            }
            serverCloseRequested = false;
            base.OnGuiClosed();
        }

        bool Send(CompanionAction action, int param)
        {
            channel.SendPacket(new CompanionActionPacket
            {
                EntityId = entity.EntityId,
                Action = (int)action,
                Role = param
            });
            TryClose();
            return true;
        }
    }
}
