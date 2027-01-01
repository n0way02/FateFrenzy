using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using FateFrenzy.Core.External;

namespace FateFrenzy.Windows;

/// <summary>
/// PetFrenzy-inspired "Update Notes / Changelog" modal tailored for FateFrenzy:
/// animated FATE crystal hero banner (no pets!), version & update badges,
/// Changelog + Credits tabs, collapsible version accordions, opt-out checkbox,
/// and centered pill dismiss button.
/// </summary>
public sealed class ChangelogWindow : Window, IDisposable
{
    private sealed record ChangeCategory(string Icon, string TitleEn, string TitlePt, Vector4 Tint, string[] ItemsEn, string[] ItemsPt);
    private sealed record ReleaseEntry(string Version, string TitleEn, string TitlePt, string DateEn, string DatePt, bool IsNew, ChangeCategory[] Categories);

    public const string MandatoryNoticeVersion = "1.9.1.0";

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "1.9.1.0" : $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        }
    }

    private static readonly ReleaseEntry[] Releases =
    [
        new(
            Version: "1.9.1.5",
            TitleEn: "Mount Exchange & MappingTheRealm Mor Dhona Fix!",
            TitlePt: "Correção da Troca de Mount em Mor Dhona (MappingTheRealm)!",
            DateEn: "Jan 1, 2027",
            DatePt: "01 Jan, 2027",
            IsNew: true,
            Categories:
            [
                new("🛠", "Mount Exchange, Vouchers & Navmesh Fixes", "Correções de Troca de Mount, Vouchers & Navmesh", new Vector4(0.16f, 0.56f, 0.42f, 0.55f),
                    [
                        "FIXED MOR DHONA MOUNT EXCHANGE LOOP: NavmeshIPC now verifies the MappingTheRealm mesh matches the current TerritoryId AND that the legacy vnavmesh bridge is ready before issuing movement (prevents instant silent pathfind faults right after teleporting to Mor Dhona).",
                        "ROBUST EDELINA & MEETING SPOT NAVIGATION: AutoMountExchange and AutoVoucherHandoff now detect move faults, retry up to 3 times cleanly, and allow flying in Mor Dhona when far from Edelina.",
                        "RETAINER LIMSA FIX: Fixed Limsa Lominsa Lower Decks territory ID (129) when Private Inn mode is disabled.",
                    ],
                    [
                        "CORRIGIDO LOOP DA TROCA DE MOUNT EM MOR DHONA: NavmeshIPC agora confirma que a malha do MappingTheRealm pertence à zona atual (TerritoryId) e que o bridge está pronto antes de andar — evitando falhas silenciosas logo após o TP para Mor Dhona.",
                        "NAVEGAÇÃO ROBUSTA ATÉ A EDELINA: AutoMountExchange e AutoVoucherHandoff agora detectam falhas de movimento, fazem retry automático e usam voo em Mor Dhona quando longe da Edelina.",
                        "CORREÇÃO DO RETAINER EM LIMSA: Corrigido o TerritoryId de Limsa Lower Decks (129) quando o modo Private Inn está desligado.",
                    ]),
            ]),
        new(
            Version: "1.9.1.4",
            TitleEn: "FATE Together Leader Stability & Official Discord!",
            TitlePt: "Estabilidade do Líder no FATE Together & Discord Oficial!",
            DateEn: "Dec 30, 2026",
            DatePt: "30 Dez, 2026",
            IsNew: false,
            Categories:
            [
                new("🤝", "FATE Together — Leader Heartbeat & Auto-Reconnect", "FATE Together — Heartbeat do Líder & Reconexão Automática", new Vector4(0.16f, 0.56f, 0.42f, 0.55f),
                    [
                        "FIXED LEADER DROPPING SIGNAL: Leader now caches identity/zone and keeps sending heartbeats during loading screens, teleports, world travel, and heavy navmesh builds.",
                        "NON-BLOCKING AUTO-INVITE: Party auto-invites now run asynchronously so they can never stall the Leader's sync heartbeat.",
                        "AUTO-RECONNECT: Automatically rejoins the room if a brief server hiccup occurs, and server stale timeout increased from 18s to 45s.",
                        "OFFICIAL DISCORD: Added direct link to the Frenzy Plugins Discord community (discord.gg/GPPtXCNzDT) in the sidebar.",
                    ],
                    [
                        "CORRIGIDO LÍDER PERDENDO SINAL: O Líder agora mantém identidade/zona em cache e continua enviando heartbeat durante telas de loading, TPs, troca de mundo e builds pesados de navmesh.",
                        "AUTO-INVITE ASSÍNCRONO: Os convites automáticos de party agora rodam em segundo plano sem jamais travar o heartbeat do Líder.",
                        "RECONEXÃO AUTOMÁTICA: Reconecta automaticamente à sala em caso de oscilação momentânea do servidor, e timeout de sinal subiu de 18s para 45s.",
                        "DISCORD OFICIAL: Adicionado botão direto para o Discord oficial Frenzy Plugins (discord.gg/GPPtXCNzDT) na barra lateral.",
                    ]),
            ]),
        new(
            Version: "1.9.1.0",
            TitleEn: "IMPORTANT: Switch from vnavmesh to MappingTheRealm + BossMod & Wrath Combo!",
            TitlePt: "IMPORTANTE: Troque o vnavmesh pelo MappingTheRealm + BossMod & Wrath Combo!",
            DateEn: "Dec 30, 2026",
            DatePt: "30 Dez, 2026",
            IsNew: false,
            Categories:
            [
                new("⚠", "IMPORTANT: vnavmesh Discontinued — Migrate to MappingTheRealm!", "IMPORTANTE: vnavmesh Descontinuado — Migre para o MappingTheRealm!", new Vector4(0.76f, 0.22f, 0.14f, 0.62f),
                    [
                        "VNAVMESH IS OBSOLETE: The original vnavmesh plugin has been officially discontinued by its author and will stop being maintained.",
                        "WHAT TO DO NOW: Install MappingTheRealm (repo: https://love.puni.sh/ment.json) and DISABLE or UNINSTALL vnavmesh! You can install it with 1 click from FateFrenzy's main banner or Settings -> Plugins.",
                        "FULL NATIVE SUPPORT: FateFrenzy now reads MappingTheRealm's live route-building progress natively and automatically runs '/mtr vnavipc on' if needed so movement works seamlessly.",
                        "TEMPORARY COMPATIBILITY: Legacy vnavmesh still works for now while you migrate, since both share the same IPC interface — but please switch to MappingTheRealm as soon as possible!",
                    ],
                    [
                        "VNAVMESH FOI DESCONTINUADO: O plugin vnavmesh original foi marcado oficialmente como obsoleto pelo autor e vai parar de receber atualizações.",
                        "O QUE FAZER AGORA: Instale o MappingTheRealm (repo: https://love.puni.sh/ment.json) e DESATIVE ou DESINSTALE o vnavmesh! Você pode instalar em 1 clique pelo aviso na janela principal ou em Settings -> Plugins.",
                        "SUPORTE NATIVO COMPLETO: O FateFrenzy agora lê o progresso de build das rotas direto do MappingTheRealm e envia '/mtr vnavipc on' automaticamente se precisar.",
                        "COMPATIBILIDADE TEMPORÁRIA: O vnavmesh antigo continua funcionando por enquanto durante a transição, mas faça a troca para o MappingTheRealm o quanto antes!",
                    ]),
                new("★", "BossMod (Original) Recommended, Wrath Combo & Smart Dependencies", "BossMod Original Recomendado, Wrath Combo & Dependências Inteligentes", new Vector4(0.14f, 0.52f, 0.36f, 0.50f),
                    [
                        "BOSSMOD (ORIGINAL / VEYN) RECOMMENDED FOR BOTH ROTATION & AOE DODGING: Original BossMod is now the recommended default for BOTH 'Rotation plugin' and 'AoE Dodging' (full /vbm ai, /vbm cfg AIConfig, and /vbm ar support). BossMod Reborn (/bmrai) remains fully supported as well.",
                        "WRATH COMBO & SMART PLUGIN REQUIREMENTS: Added Wrath Combo (/wrath auto) support! FateFrenzy now only requires the plugins matching your chosen Rotation and AoE Dodging settings (e.g. choosing BossMod will no longer ask for Rotation Solver Reborn).",
                        "UPGRADED 1-CLICK INSTALLER: Fixed plugin installation/enabling so clicking Install on MappingTheRealm or BossMod installs the exact target plugin cleanly.",
                    ],
                    [
                        "BOSSMOD ORIGINAL (VEYN) RECOMENDADO PARA ROTAÇÃO E AOE DODGING: O BossMod original agora é o padrão recomendado para AMBAS as opções ('Rotation plugin' e 'AoE Dodging'), com suporte completo a /vbm ai, /vbm cfg AIConfig e /vbm ar. O BossMod Reborn (/bmrai) continua 100% suportado.",
                        "WRATH COMBO & DEPENDÊNCIAS INTELIGENTES: Suporte ao Wrath Combo (/wrath auto)! Agora o FateFrenzy só exige os plugins conforme o que você escolheu em Rotation e AoE Dodging (se escolher BossMod, não pede Rotation Solver Reborn).",
                        "INSTALADOR 1-CLIQUE MELHORADO: Corrigida a instalação/ativação de plugins para instalar exatamente o plugin alvo (ex: MappingTheRealm mesmo com vnavmesh antigo instalado).",
                    ]),
                new("◆", "Loop Termination, After-Run Commands, IPC API v1.0 & Fixes", "Loop Termination, Comandos After-Run, API IPC v1.0 & Correções", new Vector4(0.39f, 0.16f, 0.78f, 0.48f),
                    [
                        "LOOP TERMINATION & AFTER-RUN SLASH COMMANDS (Settings -> General, all off by default): Stop at Level, Stop when No Rested XP, Stop when Inventory is full, and an ordered Execute Commands list (with /wait support).",
                        "DEVELOPER IPC API v1.0: External plugins & SND scripts can now call FateFrenzy.RunSingleFate / RunSingleFateAt / StartZones without touching your saved settings.",
                        "TELEPORT & FOLLOW-UP FATE FIXES: Fixed post-cast teleport gap ('Another teleport is already underway'), Aetheryte Ticket prompt handling, and Domo Arigato -> Mr. Roboto (1950 -> 1951) 45s follow-up lock.",
                    ],
                    [
                        "LOOP TERMINATION & COMANDOS AFTER-RUN (Settings -> General, tudo desmarcado por padrão): Parar no Nível X, Sem Rested XP, Inventário Cheio e lista ordenada de comandos slash ao terminar (com suporte a /wait).",
                        "API IPC v1.0 PARA DEVS: Outros plugins e scripts SND agora podem chamar FateFrenzy.RunSingleFate / RunSingleFateAt / StartZones sem alterar suas configurações salvas.",
                        "CORREÇÕES DE TELEPORTE & FOLLOW-UP: Corrigido erro 'Another teleport is already underway' no intervalo pós-cast, diálogo de Aetheryte Ticket e cadeia Domo Arigato -> Mr. Roboto (45s + lock no ID 1951).",
                    ]),
            ]),
        new(
            Version: "1.9.0.0",
            TitleEn: "FATE Together, Shared FATEs Auto-Max, Remote Control & Spotlight Guide!",
            TitlePt: "FATE Together, Shared FATEs, Controle Remoto & Tutorial Interativo!",
            DateEn: "Dec 23, 2026",
            DatePt: "23 Dez, 2026",
            IsNew: false,
            Categories:
            [
                new("★", "FATE Together (Co-Op Group Rooms, 2-8 Players)", "FATE Together (Salas em Grupo de 2 a 8 Jogadores)", new Vector4(0.14f, 0.52f, 0.36f, 0.50f),
                    [
                        "PERMANENT & TEMP ROOMS: Create a room (FF-XXXX-XXXX) that survives logouts and server restarts, with a fixed Leader and optional Leader Approval.",
                        "NEW 'FOLLOW LEADER' MODE IN RUN UNTIL: Join a room and hit START with zero zones selected — automatically syncs World, Zone, Instance, and FATEs with your Leader!",
                        "SYNCHRONIZED DEPARTURE & WORLD TRAVEL: Leader broadcasts target World early so the whole group travels together, auto-leaves party before World Visit, auto-reinvites natively on arrival, and syncs FATE departure!",
                        "PARTY TELEPORT TOGGLE: Choose whether followers auto-accept Leader's 'Accept Teleport?' offers for free rides or auto-decline.",
                    ],
                    [
                        "SALAS PERMANENTES E TEMPORÁRIAS: Crie uma sala (FF-XXXX-XXXX) que sobrevive a deslogar e reinícios do servidor, com Líder fixo e Aprovação opcional.",
                        "NOVO MODO 'FOLLOW LEADER' NO RUN UNTIL: Entre na sala e clique START sem precisar marcar nenhum mapa — sincroniza Mundo, Zona, Instância e FATEs com o Líder!",
                        "SAÍDA & TROCA DE MUNDO SINCRONIZADAS: O Líder avisa o mundo de destino antes de viajar para todos chegarem juntos, desfaz a party antes do World Visit, reconvida automaticamente no novo mundo e agenda a saída para a mesma FATE!",
                        "CARONA DE TELEPORTE: Opção toggle para seguidores aceitarem automaticamente o 'Accept Teleport?' do Líder ou recusarem.",
                    ]),
                new("★", "Auto-Max Shared FATEs & Web Tracker Remote Control", "Auto-Max Shared FATEs & Controle Remoto via Site", new Vector4(0.58f, 0.44f, 0.06f, 0.50f),
                    [
                        "NEW 'SHARED FATES' STOP MODE: Select Shared FATEs under Run Until and pick 1, 2, or all 3 expansions (ShB, EW, DT). Reads live progress ([R2 18/66] / [MAX]) via Achievements, skips MAX zones, and stops when done!",
                        "WEB TRACKER REMOTE CONTROL (OWNER-ONLY): Remotely Start, Pause, Resume, Stop, switch Jobs/Gearsets, tweak zones/modes, teleport (/li home, /li inn, etc.), or run custom slash commands (/xlkill) — strictly locked to characters verified on your own account!",
                    ],
                    [
                        "NOVO MODO 'SHARED FATES' NO RUN UNTIL: Escolha 1, 2 ou as 3 expansões (ShB, EW, DT). Lê seu progresso ao vivo ([R2 18/66] / [MAX]) via Achievements, pula zonas MAX e para ao completar!",
                        "CONTROLE REMOTO NO WEB TRACKER (EXCLUSIVO DO DONO): Inicie, pause, pare, troque de Job/Gearset, mude zonas/modos, dê TP (/li home, /li inn, etc.) ou envie comandos custom (/xlkill) pelo site — bloqueado exclusivamente para personagens verificados na sua conta!",
                    ]),
                new("◆", "Spotlight Tutorial, Update Notes & Bug Fixes", "Tutorial Interativo, Notas & Correções", new Vector4(0.39f, 0.16f, 0.78f, 0.48f),
                    [
                        "FULL SPOTLIGHT TUTORIAL + UPDATE NOTES: Interactive PetFrenzy-style coach-mark tour walking through the Main Window and all 12 Settings tabs (EN / PT-BR) + this Update Notes modal.",
                        "MELEE FORLORN FIX: Melee & Tank jobs now automatically walk into melee range of Forlorn Maiden / The Forlorn (and far mobs) even while already in combat.",
                        "HQ CONSUMABLES, PARTY DECLINE & DEPENDENCY INSTALLER FIXES: Fixed HQ Food/Medicine bag detection, fixed native + 2-step Party Invite auto-decline, and fixed 1-click dependency installation on Dalamud API 15.",
                    ],
                    [
                        "TUTORIAL SPOTLIGHT COMPLETO + NOTAS: Guia interativo estilo PetFrenzy passando pela Janela Principal e todas as 12 abas das Configurações (EN / PT-BR) + esta janela de Notas.",
                        "CORREÇÃO FORLORN DE MELEE: Jobs Melee/Tank agora andam automaticamente até o alcance corpo a corpo da Forlorn Maiden / The Forlorn mesmo já estando em combate.",
                        "CORREÇÕES DE COMIDA HQ, PARTY INVITES & INSTALADOR: Corrigida detecção de comidas/poções HQ, recusa nativa + 2 etapas de Party Invites e instalador de dependências no Dalamud API 15.",
                    ]),
            ]),

        new(
            Version: "1.8.8.40",
            TitleEn: "Mid-Air Teleport, Universal Relic IDs & Follow-Up Chains",
            TitlePt: "Teleporte no Ar, IDs Universais da Relíquia & Chains",
            DateEn: "Dec 22, 2026",
            DatePt: "22 Dez, 2026",
            IsNew: false,
            Categories:
            [
                new("★", "Quality of Life & Bug Fixes", "Qualidade de Vida & Correções", new Vector4(0.14f, 0.48f, 0.56f, 0.48f),
                    [
                        "UNIVERSAL RELIC COUNTER: Switched Demiatma tracking to numeric Item IDs (47744-47749) so Relic Mode works across English, Japanese, German, and French clients.",
                        "MID-AIR NATIVE TELEPORT: Teleports directly while flying without landing or dismounting first (preventing cliff/water stuck spots), and clears stray aggro mobs before teleporting.",
                        "FOLLOW-UP FATE CHAINS: Increased follow-up chain wait to 25s and added explicit tracking for Domo Arigato -> Mr. Roboto.",
                        "NEW TOOLBAR SHORTCUTS: Added 1-click Report Bug button (GitHub Issues) and unified Patreon / Ko-Fi support pill.",
                    ],
                    [
                        "CONTADOR DE RELÍQUIA UNIVERSAL: Rastreamento de Demiatmas atualizado para Item IDs numéricos (47744-47749), funcionando em todos os idiomas do cliente.",
                        "TELEPORTE NATIVO NO AR: Teleporta direto voando sem precisar pousar ou desmontar (evitando travar em penhascos/água) e limpa mobs com aggro antes de teleportar.",
                        "FATES EM CADEIA (FOLLOW-UP): Espera aumentada para 25s e suporte explícito para Domo Arigato -> Mr. Roboto.",
                        "NOVOS ATALHOS: Adicionado botão de Reportar Bug (GitHub Issues) e botão unificado de apoio Patreon / Ko-Fi.",
                    ]),
            ]),
    ];

    private readonly HashSet<string> expandedVersions = new(StringComparer.Ordinal) { Releases[0].Version };
    private int activeTab; // 0 = Changelog, 1 = Credits
    private int resetScrollFrames;
    private float animTime;

    public ChangelogWindow()
        : base("FateFrenzy — Update Notes###FateFrenzyChangelog",
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        Size = new Vector2(560f, 590f);
        SizeCondition = ImGuiCond.Always;
        IsOpen = false;
    }

    public void Dispose() { }

    public override void OnOpen()
    {
        resetScrollFrames = 2;
        activeTab = 0;
        expandedVersions.Clear();
        expandedVersions.Add(Releases[0].Version);
    }

    public override void OnClose() => MarkSeen();

    public override void PreDraw()
    {
        var vp = ImGui.GetMainViewport();
        var center = vp.WorkPos + vp.WorkSize * 0.5f;
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
    }

    public static void MarkSeen()
    {
        var cfg = Plugin.Cfg;
        var ver = CurrentVersion;
        if (!string.Equals(cfg.LastSeenChangelogVersion, ver, StringComparison.Ordinal))
        {
            cfg.LastSeenChangelogVersion = ver;
            cfg.Save();
        }
    }

    private static bool IsPt => string.Equals(Plugin.Cfg.TutorialLanguage, "pt", StringComparison.OrdinalIgnoreCase);
    private static string T(string en, string pt) => IsPt ? pt : en;

    public override void Draw()
    {
        animTime += ImGui.GetIO().DeltaTime;
        var cfg = Plugin.Cfg;
        var t = animTime;

        using var style = Styling.PushWindowStyle();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 14f);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.075f, 0.020f, 0.140f, 0.98f));
        ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.58f, 0.34f, 0.94f, 0.65f));

        try
        {
            var winW = ImGui.GetWindowSize().X;
            var dl = ImGui.GetWindowDrawList();

            // ── 1. TOP ANIMATED FATE-CRYSTAL HERO BANNER (NO PETS!) ──
            const float bannerH = 122f;
            var bMin = ImGui.GetCursorScreenPos();
            var bMax = bMin + new Vector2(winW, bannerH);

            dl.AddRectFilledMultiColor(
                bMin,
                bMax,
                Rgba(0.18f, 0.04f, 0.38f, 1f),
                Rgba(0.32f, 0.08f, 0.52f, 1f),
                Rgba(0.12f, 0.03f, 0.24f, 1f),
                Rgba(0.08f, 0.02f, 0.16f, 1f));

            // Subtle ambient rings
            dl.AddCircle(bMin + new Vector2(winW * 0.18f, bannerH * 0.52f), 54f, Rgba(1f, 0.90f, 0.25f, 0.10f), 32, 1.5f);
            dl.AddCircle(bMin + new Vector2(winW * 0.72f, bannerH * 0.35f), 42f, Rgba(0.64f, 0.38f, 1.0f, 0.14f), 28, 1.4f);

            // Animated glowing FATE Crystal + orbiting gemstone shards
            DrawFloatingFateCrystal(dl, bMin + new Vector2(88f, 58f), t);

            // Twinkling sparks
            for (var s = 0; s < 12; s++)
            {
                var sx = bMin.X + ((s * 89 + 41) % (int)(winW - 28)) + 14f;
                var sy = bMin.Y + ((s * 43 + 17) % (int)(bannerH - 34)) + 10f;
                var tw = 0.30f + 0.70f * MathF.Abs(MathF.Sin(t * 2.0f + s * 1.15f));
                dl.AddCircleFilled(new Vector2(sx, sy), s % 3 == 0 ? 2.0f : 1.3f, Rgba(1f, 0.95f, 0.58f, 0.55f * tw));
            }

            // Bottom fade + brand mark
            dl.AddRectFilledMultiColor(
                new Vector2(bMin.X, bMax.Y - 34f),
                bMax,
                Rgba(0.075f, 0.020f, 0.140f, 0.00f),
                Rgba(0.075f, 0.020f, 0.140f, 0.00f),
                Rgba(0.075f, 0.020f, 0.140f, 0.98f),
                Rgba(0.075f, 0.020f, 0.140f, 0.98f));

            dl.AddText(new Vector2(bMax.X - 204f, bMax.Y - 38f), ColU32(Styling.BrandYellow), "★ FATEFRENZY");
            dl.AddText(new Vector2(bMax.X - 204f, bMax.Y - 21f), Rgba(0.86f, 0.80f, 0.96f, 0.85f), "AUTOMATED FATE GRINDER");

            // Top-right floating glass action pill (EN/PT | ♥ | ×)
            const float pillW = 114f;
            const float pillH = 26f;
            var pillMin = new Vector2(bMax.X - pillW - 12f, bMin.Y + 10f);
            dl.AddRectFilled(pillMin, pillMin + new Vector2(pillW, pillH), Rgba(0.06f, 0.01f, 0.12f, 0.82f), 13f);
            dl.AddRect(pillMin, pillMin + new Vector2(pillW, pillH), Rgba(1f, 1f, 1f, 0.18f), 13f);

            ImGui.SetCursorScreenPos(pillMin + new Vector2(6f, 3f));
            ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.16f));
            if (ImGui.SmallButton(IsPt ? "PT##FfChgLang" : "EN##FfChgLang"))
            {
                cfg.TutorialLanguage = IsPt ? "en" : "pt";
                cfg.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("Switch language (EN / PT-BR)", "Trocar idioma (EN / PT-BR)"));

            ImGui.SameLine(0, 4f);
            ImGui.PushStyleColor(ImGuiCol.Text, Styling.BrandYellow);
            if (ImGui.SmallButton("♥##FfChgSup"))
                UrlActions.OpenInBrowser("https://www.patreon.com/cw/n0way02");
            ImGui.PopStyleColor();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("Support on Patreon ♥", "Apoiar no Patreon ♥"));

            ImGui.SameLine(0, 4f);
            if (ImGui.SmallButton("×##FfChgClose"))
            {
                MarkSeen();
                IsOpen = false;
            }
            ImGui.PopStyleColor(2);

            ImGui.SetCursorScreenPos(new Vector2(bMin.X, bMax.Y));
            ImGui.Dummy(new Vector2(winW, 6f));

            // ── 2. HEADER STRIP (Title + Version & Updates Pills) ──
            const float sidePad = 16f;
            var contentW = winW - sidePad * 2f;
            ImGui.SetCursorPosX(sidePad);

            var hdrStart = ImGui.GetCursorScreenPos();
            ImGui.BeginGroup();
            ImGui.TextColored(Styling.TextStrong, "FateFrenzy");
            ImGui.SameLine(0, 8f);
            ImGui.TextColored(Styling.AccentVioletSoft, T("Update Notes", "Notas de Atualização"));
            ImGui.TextColored(Styling.BrandYellow, T("★ What's New", "★ Novidades"));
            ImGui.SameLine(0, 8f);
            ImGui.TextColored(Styling.TextDim, T("MappingTheRealm Migration & BossMod Default", "Migração MappingTheRealm & BossMod Padrão"));
            ImGui.EndGroup();

            var verTxt = $"● v{CurrentVersion}";
            var newCount = 0;
            foreach (var r in Releases) if (r.IsNew) newCount++;
            var updTxt = T($"★ {newCount} new release", $"★ {newCount} novidade");
            var verW = ImGui.CalcTextSize(verTxt).X + 18f;
            var updW = ImGui.CalcTextSize(updTxt).X + 18f;
            const float badgeH = 22f;
            var rightEdge = hdrStart.X + contentW;

            var updMin = new Vector2(rightEdge - updW, hdrStart.Y + 4f);
            dl.AddRectFilled(updMin, updMin + new Vector2(updW, badgeH), Rgba(0.14f, 0.56f, 0.32f, 0.90f), 11f);
            dl.AddRect(updMin, updMin + new Vector2(updW, badgeH), Rgba(0.35f, 0.92f, 0.58f, 0.65f), 11f);
            dl.AddText(updMin + new Vector2(9f, 3f), ColU32(Styling.TextStrong), updTxt);

            var verMin = new Vector2(updMin.X - verW - 8f, hdrStart.Y + 4f);
            dl.AddRectFilled(verMin, verMin + new Vector2(verW, badgeH), Rgba(0.24f, 0.08f, 0.42f, 0.95f), 11f);
            dl.AddRect(verMin, verMin + new Vector2(verW, badgeH), Rgba(0.75f, 0.48f, 0.98f, 0.55f), 11f);
            dl.AddText(verMin + new Vector2(9f, 3f), ColU32(Styling.BrandYellow), verTxt);

            ImGui.Dummy(new Vector2(0, 8f));

            // ── 3. TWO-TAB UNDERLINE BAR (Changelog | Credits) ──
            var tabOrigin = new Vector2(bMin.X + sidePad, ImGui.GetCursorScreenPos().Y);
            var halfW = contentW * 0.5f;
            const float tabH = 30f;

            ImGui.SetCursorScreenPos(tabOrigin);
            ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.06f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.10f));

            ImGui.PushStyleColor(ImGuiCol.Text, activeTab == 0 ? Styling.TextStrong : Styling.TextMuted);
            if (ImGui.Button(T("≡  Changelog##FfTabChg", "≡  Changelog##FfTabChg"), new Vector2(halfW, tabH)))
            {
                activeTab = 0;
                resetScrollFrames = 1;
            }
            ImGui.PopStyleColor();

            ImGui.SameLine(0, 0);
            ImGui.PushStyleColor(ImGuiCol.Text, activeTab == 1 ? Styling.TextStrong : Styling.TextMuted);
            if (ImGui.Button(T("♥  Credits##FfTabCred", "♥  Créditos##FfTabCred"), new Vector2(halfW, tabH)))
            {
                activeTab = 1;
                resetScrollFrames = 1;
            }
            ImGui.PopStyleColor(4);

            var lineY = tabOrigin.Y + tabH;
            dl.AddLine(new Vector2(tabOrigin.X, lineY), new Vector2(tabOrigin.X + contentW, lineY), Rgba(1f, 1f, 1f, 0.12f), 1.0f);
            var activeMinX = activeTab == 0 ? tabOrigin.X : tabOrigin.X + halfW;
            dl.AddLine(new Vector2(activeMinX, lineY), new Vector2(activeMinX + halfW, lineY), ColU32(Styling.BrandYellow), 2.5f);

            ImGui.Dummy(new Vector2(0, 8f));

            // ── 4. SCROLLABLE CONTENT AREA ──
            const float footerReserve = 94f;
            var scrollH = MathF.Max(140f, ImGui.GetContentRegionAvail().Y - footerReserve);
            ImGui.SetCursorPosX(sidePad);
            ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
            ImGui.BeginChild("##FfChangelogScroll", new Vector2(contentW, scrollH), false);
            ImGui.PopStyleColor();

            if (resetScrollFrames > 0)
            {
                ImGui.SetScrollY(0f);
                resetScrollFrames--;
            }

            if (activeTab == 0)
                DrawChangelogAccordionList(ImGui.GetContentRegionAvail().X);
            else
                DrawCreditsTab(ImGui.GetContentRegionAvail().X);

            ImGui.EndChild();

            // ── 5. FOOTER: Opt-out checkbox + Centered Pill Button ──
            ImGui.Dummy(new Vector2(0, 4f));
            var optLabel = T(
                "Don't show automatically on future updates##FfChgOptOut",
                "Não mostrar automaticamente nas próximas atualizações##FfChgOptOut");
            var optVisLabel = optLabel.Split("##")[0];
            var optW = ImGui.CalcTextSize(optVisLabel).X + 28f;
            ImGui.SetCursorPosX(MathF.Max(sidePad, (winW - optW) * 0.5f));
            var dontAutoShow = !cfg.AutoShowChangelogOnUpdate;
            if (ImGui.Checkbox(optLabel, ref dontAutoShow))
            {
                cfg.AutoShowChangelogOnUpdate = !dontAutoShow;
                cfg.Save();
            }

            ImGui.Dummy(new Vector2(0, 4f));
            const float okW = 190f;
            ImGui.SetCursorPosX((winW - okW) * 0.5f);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 16f);
            ImGui.PushStyleColor(ImGuiCol.Button, Styling.BrandYellow);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Styling.BrandYellowSoft);
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.08f, 0.03f, 0.14f, 1f));
            if (ImGui.Button(T("✓  Got it!", "✓  Entendi!"), new Vector2(okW, 32f)))
            {
                MarkSeen();
                IsOpen = false;
            }
            ImGui.PopStyleColor(3);
            ImGui.PopStyleVar();
        }
        finally
        {
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(2);
        }
    }

    private static void DrawFloatingFateCrystal(ImDrawListPtr dl, Vector2 center, float t)
    {
        var bob = MathF.Sin(t * 2.2f) * 4.5f;
        var c = center + new Vector2(0f, bob);

        // Soft pulsing outer aura
        var pulse = 0.5f + 0.5f * MathF.Sin(t * 3.0f);
        dl.AddCircleFilled(c, 34f + pulse * 4f, Rgba(0.56f, 0.25f, 0.95f, 0.18f));
        dl.AddCircle(c, 30f, Rgba(1.00f, 0.90f, 0.00f, 0.35f + pulse * 0.20f), 32, 1.5f);

        // Faceted FATE crystal diamond (left & right shaded halves)
        var top    = c + new Vector2(0f, -26f);
        var bottom = c + new Vector2(0f,  26f);
        var left   = c + new Vector2(-17f, 0f);
        var right  = c + new Vector2( 17f, 0f);

        dl.AddTriangleFilled(top, left, c, Rgba(0.68f, 0.36f, 1.00f, 0.95f));
        dl.AddTriangleFilled(top, c, right, Rgba(0.98f, 0.88f, 0.24f, 0.95f));
        dl.AddTriangleFilled(bottom, left, c, Rgba(0.38f, 0.14f, 0.72f, 0.95f));
        dl.AddTriangleFilled(bottom, c, right, Rgba(0.56f, 0.26f, 0.92f, 0.95f));

        dl.AddQuad(top, right, bottom, left, Rgba(1f, 0.96f, 0.65f, 0.90f), 1.6f);

        // 3 orbiting gemstone motes
        for (var i = 0; i < 3; i++)
        {
            var angle = t * 1.6f + i * (MathF.PI * 2f / 3f);
            var ox = MathF.Cos(angle) * 44f;
            var oy = MathF.Sin(angle) * 16f;
            var p = c + new Vector2(ox, oy);
            var col = i == 0 ? Rgba(1f, 0.90f, 0.10f, 0.92f) : Rgba(0.72f, 0.50f, 1.00f, 0.88f);
            dl.AddCircleFilled(p, i == 0 ? 3.5f : 2.6f, col);
        }
    }

    private void DrawChangelogAccordionList(float width)
    {
        var dl = ImGui.GetWindowDrawList();

        for (var i = 0; i < Releases.Length; i++)
        {
            var rel = Releases[i];
            var isOpen = expandedVersions.Contains(rel.Version);

            if (i > 0) ImGui.Dummy(new Vector2(0, 6f));

            var cardMin = ImGui.GetCursorScreenPos();
            const float hdrH = 36f;

            ImGui.InvisibleButton($"##FfRelHdr_{rel.Version}", new Vector2(width, hdrH));
            var hovered = ImGui.IsItemHovered();
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                if (!expandedVersions.Remove(rel.Version))
                    expandedVersions.Add(rel.Version);
                isOpen = expandedVersions.Contains(rel.Version);
            }

            var hdrBg = hovered
                ? Rgba(0.18f, 0.06f, 0.34f, 0.95f)
                : Rgba(0.13f, 0.04f, 0.25f, 0.92f);
            dl.AddRectFilled(cardMin, cardMin + new Vector2(width, hdrH), hdrBg, 8f);
            dl.AddRect(cardMin, cardMin + new Vector2(width, hdrH),
                isOpen ? Rgba(0.75f, 0.50f, 0.98f, 0.55f) : Rgba(1f, 1f, 1f, 0.14f), 8f);

            var titleStr = $"★  v{rel.Version} - {T(rel.TitleEn, rel.TitlePt)}";
            var textY = cardMin.Y + (hdrH - ImGui.GetTextLineHeight()) * 0.5f;
            dl.AddText(new Vector2(cardMin.X + 12f, textY), ColU32(Styling.BrandYellow), titleStr);

            if (rel.IsNew)
            {
                var tW = ImGui.CalcTextSize(titleStr).X;
                var newStr = T("New", "Novo");
                var nW = ImGui.CalcTextSize(newStr).X + 12f;
                var datePreviewW = ImGui.CalcTextSize($"{T(rel.DateEn, rel.DatePt)}   v").X + 20f;
                if (cardMin.X + 20f + tW + nW < cardMin.X + width - datePreviewW)
                {
                    var newPos = new Vector2(cardMin.X + 20f + tW, cardMin.Y + 9f);
                    dl.AddRectFilled(newPos, newPos + new Vector2(nW, 18f), Rgba(0.15f, 0.58f, 0.34f, 0.92f), 9f);
                    dl.AddText(newPos + new Vector2(6f, 1.5f), ColU32(Styling.TextStrong), newStr);
                }
            }

            var dateStr = $"{T(rel.DateEn, rel.DatePt)}   {(isOpen ? "v" : ">")}";
            var dW = ImGui.CalcTextSize(dateStr).X;
            dl.AddText(new Vector2(cardMin.X + width - dW - 12f, textY), ColU32(Styling.TextMuted), dateStr);

            if (!isOpen) continue;

            ImGui.Dummy(new Vector2(0, 3f));
            var bodyMin = ImGui.GetCursorScreenPos();
            ImGui.BeginGroup();
            ImGui.Dummy(new Vector2(width, 4f));

            foreach (var cat in rel.Categories)
            {
                var stripMin = new Vector2(bodyMin.X + 10f, ImGui.GetCursorScreenPos().Y);
                var stripW = width - 20f;
                const float stripH = 24f;
                dl.AddRectFilled(stripMin, stripMin + new Vector2(stripW, stripH), ColU32(cat.Tint), 6f);
                dl.AddText(stripMin + new Vector2(10f, 4f), ColU32(Styling.TextStrong), $"{cat.Icon}  {T(cat.TitleEn, cat.TitlePt)}");
                ImGui.Dummy(new Vector2(width, stripH + 4f));

                var items = IsPt ? cat.ItemsPt : cat.ItemsEn;
                foreach (var item in items)
                {
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + 14f);
                    ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width - 28f);
                    ImGui.TextColored(Styling.TextStrong, $"•  {item}");
                    ImGui.PopTextWrapPos();
                    ImGui.Dummy(new Vector2(0, 2f));
                }
                ImGui.Dummy(new Vector2(0, 4f));
            }
            ImGui.EndGroup();

            var bodyMax = new Vector2(bodyMin.X + width, ImGui.GetCursorScreenPos().Y + 2f);
            dl.AddRect(bodyMin, bodyMax, Rgba(0.75f, 0.50f, 0.98f, 0.28f), 8f);
        }
    }

    private static void DrawCreditsTab(float width)
    {
        var dl = ImGui.GetWindowDrawList();

        // Card 1: Author
        var c1Min = ImGui.GetCursorScreenPos();
        ImGui.BeginGroup();
        ImGui.Dummy(new Vector2(width, 6f));
        ImGui.Indent(12f);
        ImGui.TextColored(Styling.BrandYellow, "FateFrenzy — Automated FATE Grinder");
        ImGui.TextColored(Styling.TextMuted, "Author: n0way02  •  Part of the Frenzy Suite");
        ImGui.Dummy(new Vector2(0, 6f));
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width - 24f);
        ImGui.TextColored(Styling.TextSecondary, T(
            "Thank you for using FateFrenzy! Every bit of feedback, bug report, and support helps keep routes, patches, and the live FATE tracker server running.",
            "Obrigado por usar o FateFrenzy! Cada feedback, reporte de bug e apoio ajuda a manter as rotas, atualizações e o servidor do FATE Tracker no ar."));
        ImGui.PopTextWrapPos();
        ImGui.Unindent(12f);
        ImGui.Dummy(new Vector2(width, 8f));
        ImGui.EndGroup();
        var c1Max = new Vector2(c1Min.X + width, ImGui.GetCursorScreenPos().Y);
        dl.AddRect(c1Min, c1Max, Rgba(0.75f, 0.50f, 0.98f, 0.28f), 8f);

        ImGui.Dummy(new Vector2(0, 10f));

        // Card 2: Community & Support links
        var c2Min = ImGui.GetCursorScreenPos();
        ImGui.BeginGroup();
        ImGui.Dummy(new Vector2(width, 8f));
        ImGui.Indent(12f);
        ImGui.TextColored(Styling.AccentVioletSoft, T("Community & Support", "Comunidade & Apoio"));
        ImGui.Dummy(new Vector2(0, 6f));

        var btnW = (width - 32f) * 0.5f;

        if (ImGui.Button(T("★  Web Tracker", "★  FATE Web Tracker"), new Vector2(btnW, 30f)))
            UrlActions.OpenInBrowser("https://n0wayplugins.discloud.app/tracker");
        ImGui.SameLine(0, 8f);
        if (ImGui.Button("GitHub / Report Bug", new Vector2(btnW, 30f)))
            UrlActions.OpenInBrowser("https://github.com/n0way02/FateFrenzy/issues");

        ImGui.Dummy(new Vector2(0, 4f));
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.49f, 0.23f, 0.93f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.58f, 0.33f, 1.00f, 1f));
        if (ImGui.Button("♥  Patreon", new Vector2(btnW, 30f)))
            UrlActions.OpenInBrowser("https://www.patreon.com/cw/n0way02");
        ImGui.PopStyleColor(2);

        ImGui.SameLine(0, 8f);
        ImGui.PushStyleColor(ImGuiCol.Button, Styling.BrandYellow);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Styling.BrandYellowSoft);
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.08f, 0.03f, 0.14f, 1f));
        if (ImGui.Button("♥  Ko-Fi", new Vector2(btnW, 30f)))
            UrlActions.OpenInBrowser("https://ko-fi.com/n0way02");
        ImGui.PopStyleColor(3);

        ImGui.Unindent(12f);
        ImGui.Dummy(new Vector2(width, 10f));
        ImGui.EndGroup();
        var c2Max = new Vector2(c2Min.X + width, ImGui.GetCursorScreenPos().Y);
        dl.AddRect(c2Min, c2Max, Rgba(0.75f, 0.50f, 0.98f, 0.28f), 8f);
    }

    private static uint Rgba(float r, float g, float b, float a) =>
        ImGui.GetColorU32(new Vector4(r, g, b, a));

    private static uint ColU32(Vector4 c) => ImGui.GetColorU32(c);
}
