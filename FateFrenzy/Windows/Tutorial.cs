using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using FateFrenzy.Core.External;

namespace FateFrenzy.Windows;

/// <summary>
/// Interactive Spotlight / Coach-Mark Guided Tutorial (PetFrenzy & TexFrenzy style).
/// Renders over both MainWindow and ConfigWindow, automatically opening Settings and
/// switching through every configuration tab so users learn every option step-by-step.
/// </summary>
internal static class Tutorial
{
    private const string PatreonUrl = "https://www.patreon.com/cw/n0way02";
    private const string KofiUrl = "https://ko-fi.com/n0way02";
    private const string GithubUrl = "https://github.com/n0way02/FateFrenzy";

    private sealed record StepDef(
        string TargetKey,
        string TitleEn,
        string TitlePt,
        string BodyEn,
        string BodyPt,
        string? ConfigTab = null,
        bool IsLanguageChoice = false,
        bool IsFinal = false);

    private static readonly StepDef[] Steps =
    [
        new(
            TargetKey: "",
            TitleEn: "Welcome to FateFrenzy!",
            TitlePt: "Bem-vindo ao FateFrenzy!",
            BodyEn: "Your automated FATE grinder for Bicolor Gemstones, Shared FATEs (60/60), Relic Demiatmas, and Job Leveling.\n\nChoose your language below to start a full step-by-step tour of the main window and every Settings tab!",
            BodyPt: "Seu farmador automático de FATEs para Bicolor Gemstones, Shared FATEs (60/60), Demiatmas de Relíquia e Leveling de Jobs.\n\nEscolha seu idioma abaixo para começar o tour completo pela janela principal e por cada aba das Configurações!",
            IsLanguageChoice: true),

        new(
            TargetKey: "status_card",
            TitleEn: "1. Status Card & Required Plugins",
            TitlePt: "1. Cartão de Status e Plugins Obrigatórios",
            BodyEn: "Shows at a glance if you're ready to grind:\n• Green (READY): All plugins installed and zones picked.\n• Yellow (PICK ZONES): Select at least one zone below.\n• Red (SETUP NEEDED): Missing required plugins — install vnavmesh, Lifestream, and a combat/dodging plugin (BossMod Reborn / Rotation Solver Reborn).",
            BodyPt: "Mostra na hora se está tudo pronto para farmar:\n• Verde (READY): Plugins ok e zonas escolhidas.\n• Amarelo (PICK ZONES): Marque pelo menos uma zona abaixo.\n• Vermelho (SETUP NEEDED): Faltam plugins obrigatórios — instale vnavmesh, Lifestream e um plugin de combate/desvio (BossMod Reborn / Rotation Solver Reborn)."),

        new(
            TargetKey: "top_toolbar",
            TitleEn: "2. Top Toolbar Icons",
            TitlePt: "2. Barra Superior (Atalhos)",
            BodyEn: "Quick access to every tool:\n• Globe: Live FATE Web Tracker in your browser.\n• Chart: Run History & Gemstone/XP stats.\n• Plug: Dependencies check & missing plugin installer.\n• Bug: Report a bug or suggest a feature on GitHub.\n• Star / ?: Open Update Notes or replay this Tutorial anytime.\n• Info / Cog: About & full Settings window.\n• Patreon / Ko-Fi: Support FateFrenzy's development!",
            BodyPt: "Acesso rápido a todas as ferramentas:\n• Globo: FATE Web Tracker ao vivo no navegador.\n• Gráfico: Histórico de runs e estatísticas de Gemstones/XP.\n• Plug: Checagem de dependências obrigatórias.\n• Bug: Reportar bug ou sugerir melhoria no GitHub.\n• Estrela / ?: Abrir Notas de Atualização ou rever este Tutorial.\n• Info / Engrenagem: Sobre e janela completa de Configurações.\n• Patreon / Ko-Fi: Apoie o desenvolvimento do FateFrenzy!"),

        new(
            TargetKey: "zone_picker",
            TitleEn: "3. Zone Picker & Grind Order Queue",
            TitlePt: "3. Seletor de Zonas e Ordem da Fila",
            BodyEn: "• Switch expansion tabs (ARR through DT) and tick the zones you want to farm.\n• Numbers (#1, #2...) show the exact rotation order — reorder or remove them in the strip above.\n• Gold badges [R2 18/66] / green [MAX] show live Shared FATE progress, and lightning icons show active FATEs right now.\n• With Relic Mode enabled in Settings, Dawntrail zones also show your Demiatma counter (X/3)!",
            BodyPt: "• Alterne entre as abas de expansão (ARR até DT) e marque as zonas que deseja farmar.\n• Os números (#1, #2...) mostram a ordem exata de rotação — reordene ou remova na barra acima.\n• Selos [R2 18/66] / [MAX] mostram seu progresso de Shared FATEs ao vivo e o raio amarelo mostra quantas FATEs estão ativas agora.\n• Com o Modo Relíquia ligado nas Configurações, zonas de Dawntrail também mostram o contador de Demiatmas (X/3)!"),

        new(
            TargetKey: "goal_summary",
            TitleEn: "4. Run Until (Stop Goal, Shared FATEs & Follow Leader)",
            TitlePt: "4. Condição de Parada ('Run until', Shared FATEs & Follow Leader)",
            BodyEn: "Choose when FateFrenzy should stop:\n• Gemstones / FATEs / Time / Endless: Classic grind goals.\n• Shared FATEs: Pick 1, 2, or all 3 expansions (ShB / EW / DT) to auto-queue incomplete zones, skip [MAX] zones, and stop at MAX!\n• Follow Leader: Join a FATE Together room and hit START with zero zones selected — follows your Leader across Worlds, Zones, Instances & FATEs!\n\nUse 'Then' to pick what happens after: Stay, Return to Inn, Log out, or Close the game!",
            BodyPt: "Escolha quando o FateFrenzy deve parar:\n• Gemstones / FATEs / Time / Endless: Metas clássicas de farm.\n• Shared FATEs: Escolha 1, 2 ou as 3 expansões (ShB / EW / DT) para enfileirar zonas incompletas, pular [MAX] e parar no máximo!\n• Follow Leader: Entre em uma sala do FATE Together e clique START sem marcar nenhum mapa — segue o Líder em Mundos, Zonas, Instâncias e FATEs!\n\nUse 'Then' para escolher o que fazer ao terminar: Ficar parado, Ir para a Pousada, Deslogar ou Fechar o jogo!"),

        new(
            TargetKey: "start_button",
            TitleEn: "5. Start, Mid-Air Teleport & Smart Pause",
            TitlePt: "5. Iniciar, Teleporte no Ar e Pausa Inteligente",
            BodyEn: "Click START when ready!\n• Teleports mid-air without landing (no cliff/water stuck bugs) and clears stray aggro mobs automatically.\n• Auto-pauses if you enter a Duty/Instance, and you can toggle pause anytime with '/ff pause'.\n\nNext, let's open Settings and walk through every tab!",
            BodyPt: "Clique em START quando estiver pronto!\n• Teleporta direto no ar sem precisar pousar (evitando travar em penhascos/água) e limpa mobs com aggro automaticamente.\n• Pausa sozinho se você entrar em uma Duty/Instância, e você pode pausar/retomar com '/ff pause'.\n\nAgora vamos abrir as Configurações e ver cada aba!"),

        // ── SETTINGS WALKTHROUGH (automatically opens ConfigWindow & switches tabs!) ──
        new(
            TargetKey: "cfg_center",
            ConfigTab: "General",
            TitleEn: "Settings 1/12 — General",
            TitlePt: "Configurações 1/12 — Geral (General)",
            BodyEn: "Core behavior & automation controls:\n• Combat & Dodging Plugins: Choose Rotation Solver Reborn, BossMod Reborn, Wrath, etc.\n• Relic Mode: Tracks Dawntrail Demiatmas (3 per zone) and auto-swaps completed zones.\n• Multi-Zone / World Rotation: Rotate worlds or swap empty zones automatically.\n• Remote Control & Auto-Resume: Control your character from the Web Tracker and keep sessions safe.",
            BodyPt: "Controles principais de automação:\n• Plugins de Combate e Desvio: Escolha Rotation Solver Reborn, BossMod Reborn, Wrath, etc.\n• Modo Relíquia: Rastreia Demiatmas de Dawntrail (3 por zona) e troca automaticamente de zona ao completar.\n• Multi-Zona / Rotação de Mundos: Troca de zona vazia ou gira mundos sozinho.\n• Controle Remoto & Auto-Resume: Controle seu personagem pelo Web Tracker e mantenha sessões longas seguras."),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "Together",
            TitleEn: "Settings 2/12 — FATE Together (Co-Op Rooms)",
            TitlePt: "Configurações 2/12 — FATE Together (Salas em Grupo)",
            BodyEn: "Grind FATEs together with 2 to 8 friends!\n• Permanent or Temp Rooms: Keeps your Room Code (FF-XXXX-XXXX) and members across logouts & server restarts, with a fixed Leader and optional Leader Approval.\n• Synced Departure & World Travel: Everyone leaves party before World Travel, arrives together, auto-reinvites natively, and departs for the exact same FATE at the same time!\n• Party Teleport Toggle: Auto-accept Leader's 'Accept Teleport?' offers for free rides or auto-decline.",
            BodyPt: "Farme FATEs em grupo com 2 até 8 amigos!\n• Salas Permanentes ou Temporárias: Mantém o Código da Sala (FF-XXXX-XXXX) e membros mesmo após deslogar ou reiniciar o servidor, com Líder fixo e Aprovação opcional.\n• Viagem & Saída Sincronizadas: Todos saem da party antes do World Visit, chegam juntos no novo mundo, reconvidam automaticamente e decolam juntos para a mesma FATE!\n• Carona de TP: Escolha aceitar automaticamente o 'Accept Teleport?' do Líder ou recusar."),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "Filters",
            TitleEn: "Settings 3/12 — FATE Filters",
            TitlePt: "Configurações 3/12 — Filtros de FATE (FATE filters)",
            BodyEn: "Control which FATEs the bot engages or skips:\n• Min Time Remaining & Max Progress %: Avoids flying to FATEs about to expire or finish.\n• Skipped FATE Rules: Skip Escort, Collection, Boss, or Defense FATEs if you prefer.\n• Blacklist & Sort Order: Blacklist problematic FATE IDs and prioritize Bonus XP / Twist of Fate / Progress / Distance.",
            BodyPt: "Controle quais FATEs o bot faz ou ignora:\n• Tempo Mínimo e Progresso Máximo %: Evita voar pra FATEs que já estão acabando.\n• Regras Ignoradas: Pule FATEs de Escolta, Coleta, Boss ou Defesa se preferir.\n• Blacklist e Ordem de Prioridade: Bloqueie FATEs problemáticas e priorize Bônus de XP / Twist of Fate / Progresso / Distância."),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "Classes",
            TitleEn: "Settings 4/12 — Class Queue",
            TitlePt: "Configurações 4/12 — Fila de Classes (Class queue)",
            BodyEn: "Level multiple jobs automatically in one session!\n• Add gearsets with a target level cap for each job.\n• Enable 'Apply Class on Start' to equip the first incomplete job automatically.\n• When a job reaches its target level, FateFrenzy swaps to the next gearset in the queue (and stops or keeps grinding when the queue finishes).",
            BodyPt: "Upe vários jobs automaticamente em uma única sessão!\n• Adicione gearsets definindo o nível alvo de cada job.\n• Ative 'Apply Class on Start' para equipar o primeiro job pendente ao iniciar.\n• Quando o job atingir o nível alvo, o FateFrenzy troca sozinho para o próximo gearset da fila."),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "Gemstones",
            TitleEn: "Settings 5/12 — Gemstones",
            TitlePt: "Configurações 5/12 — Gemstones (Bicolor)",
            BodyEn: "Never waste capped Bicolor Gemstones again!\n• Enable 'Trade on Cap' and set your threshold (up to 1500).\n• Pick the item/voucher to buy from the Bicolor Gemstone Trader.\n• Choose Spend All, Fixed Amount, or Buy Quantity, plus an optional Gemstone reserve, then resume grinding automatically.",
            BodyPt: "Nunca mais desperdice Bicolor Gemstones no limite!\n• Ative 'Trade on Cap' e defina o limite (até 1500).\n• Escolha qual item ou voucher comprar no Bicolor Gemstone Trader.\n• Escolha Gastar Tudo, Quantia Fixa ou Quantidade de Itens (com reserva opcional) e volte ao farm automaticamente."),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "Vouchers",
            TitleEn: "Settings 6/12 — Voucher & Mount",
            TitlePt: "Configurações 6/12 — Voucher & Montaria",
            BodyEn: "End-to-end Bicolor Voucher to Gil automation:\n• Solo, Supplier, or Buyer roles for trading Turali Vouchers between accounts.\n• Automatically exchanges vouchers at Edelina (e.g. Ty'aitya Whistle).\n• Lists and undercuts your mount on the Market Board via your Retainer using live Universalis prices with a safe floor price!",
            BodyPt: "Automação completa de Vouchers até virar Gil:\n• Modos Solo, Supplier ou Buyer para trocar Turali Vouchers entre contas.\n• Troca automaticamente os vouchers na Edelina (ex.: Ty'aitya Whistle).\n• Coloca à venda e faz undercut no Market Board pelo seu Retainer usando preços do Universalis com preço mínimo seguro!"),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "Repair",
            TitleEn: "Settings 7/12 — Repair",
            TitlePt: "Configurações 7/12 — Reparo (Repair)",
            BodyEn: "Keep your gear from breaking mid-grind:\n• Set your durability threshold % (e.g. 20%).\n• Choose Self-Repair (Dark Matter), NPC Mender, or Self-then-NPC fallback.\n• Optionally pick your preferred repair NPC (or default to your Grand Company mender).",
            BodyPt: "Evite que seu equipamento quebre no meio do farm:\n• Defina a durabilidade mínima % (ex.: 20%).\n• Escolha Auto-Reparo (Dark Matter), NPC Mender ou ambos (tenta sozinho e vai no NPC se faltar Dark Matter).\n• Opcionalmente escolha o NPC de reparo preferido."),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "Consumables",
            TitleEn: "Settings 8/12 — Consumables & Chocobo",
            TitlePt: "Configurações 8/12 — Consumíveis e Chocobo",
            BodyEn: "Maximize XP and survival automatically:\n• Auto-Consume: Keeps Food (+3% EXP) and medicine buffs refreshed before they expire.\n• Chocobo Stance: Summons your companion (Healer / Attacker / Defender / Free) and automatically buys Gysahl Greens if you run out!",
            BodyPt: "Maximize XP e sobrevivência automaticamente:\n• Auto-Consume: Mantém Comida (+3% EXP) e poções sempre ativos antes de acabar o buff.\n• Chocobo: Invoca seu Chocobo na postura escolhida (Healer / Attacker / Defender / Free) e compra Gysahl Greens automaticamente se acabar!"),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "Humanize",
            TitleEn: "Settings 9/12 — Humanizer",
            TitlePt: "Configurações 9/12 — Humanizer",
            BodyEn: "Make long grind sessions look completely natural:\n• Takes periodic breaks every X FATEs in your chosen hub cities.\n• Adds randomized short pauses between FATEs and subtle city wandering so your character never looks robotic.",
            BodyPt: "Deixe sessões longas de farm bem mais naturais:\n• Faz pausas periódicas a cada X FATEs nas cidades escolhidas.\n• Adiciona pequenas pausas aleatórias entre FATEs e caminhadas naturais pela cidade para não parecer robótico."),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "PartyInvites",
            TitleEn: "Settings 10/12 — Party Invites",
            TitlePt: "Configurações 10/12 — Convites de Party",
            BodyEn: "Handle random party invites safely while AFK:\n• Automatically declines incoming party invites after a randomized human delay.\n• Optionally sends a polite custom reply (via Tell or Say) so players don't think you're ignoring them.",
            BodyPt: "Lide com convites aleatórios de party com segurança:\n• Recusa automaticamente convites de party após um tempo aleatório natural.\n• Opcionalmente envia uma resposta educada (Tell ou Say) personalizada."),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "GmAlert",
            TitleEn: "Settings 11/12 — GM Alert",
            TitlePt: "Configurações 11/12 — Alerta de GM",
            BodyEn: "Instant safety net if a Game Master is detected nearby:\n• Immediately stops the run, plays a warning beep, shows a toast/chat alert, runs custom commands, or even closes the game if configured.",
            BodyPt: "Proteção imediata caso um Game Master seja detectado por perto:\n• Para o farm na hora, toca alerta sonoro, exibe aviso na tela/chat, executa comandos personalizados ou fecha o jogo se configurado."),

        new(
            TargetKey: "cfg_center",
            ConfigTab: "Discord",
            TitleEn: "Settings 12/12 — Discord Alerts",
            TitlePt: "Configurações 12/12 — Alertas no Discord",
            BodyEn: "Monitor your character from your phone or second screen!\n• Paste your Discord Webhook URL and choose which events notify you: Tells/Whispers, Party Invites, GM Alerts, Goal Reached, or Run Stopped.",
            BodyPt: "Acompanhe seu personagem pelo celular ou segunda tela!\n• Cole a URL do seu Webhook do Discord e escolha quais eventos enviam notificação: Tells/Whispers, Convites de Party, Alerta de GM, Meta Atingida ou Parada."),

        new(
            TargetKey: "",
            TitleEn: "You're All Set! Happy Grinding ♥",
            TitlePt: "Tudo Pronto! Bom Farm ♥",
            BodyEn: "You've seen every feature in FateFrenzy!\n• Use '/fatefrenzy' or '/ff' to toggle the main window.\n• Click the '?' icon in the top bar (or '/ff tutorial') anytime to replay this guide.\n\nIf FateFrenzy saves you hours of grinding, consider supporting the project below!",
            BodyPt: "Você já conhece todas as funções do FateFrenzy!\n• Use '/fatefrenzy' ou '/ff' para abrir/fechar a janela principal.\n• Clique no ícone '?' na barra superior (ou '/ff tutorial') sempre que quiser rever este guia.\n\nSe o FateFrenzy te economiza horas de farm, considere apoiar o projeto abaixo!",
            IsFinal: true),
    ];

    private static readonly Dictionary<string, (Vector2 Min, Vector2 Max)> Targets = new(StringComparer.Ordinal);
    private static int bringToFrontFrames;
    private static float animTime;
    private static bool openedConfigByTutorial;
    private static int lastAppliedStep = -1;

    public static bool IsActive { get; private set; }
    public static int StepIndex { get; private set; }

    private static bool IsPt => string.Equals(Plugin.Cfg.TutorialLanguage, "pt", StringComparison.OrdinalIgnoreCase);
    private static string T(string en, string pt) => IsPt ? pt : en;

    public static void Start()
    {
        IsActive = true;
        StepIndex = 0;
        lastAppliedStep = -1;
        openedConfigByTutorial = false;
        bringToFrontFrames = 2;
    }

    public static void Stop(Plugin? plugin, bool markCompleted)
    {
        IsActive = false;
        lastAppliedStep = -1;

        if (openedConfigByTutorial && plugin is not null)
        {
            plugin.ConfigWindow.IsOpen = false;
            openedConfigByTutorial = false;
        }

        if (markCompleted && !Plugin.Cfg.CompletedTutorial)
        {
            Plugin.Cfg.CompletedTutorial = true;
            Plugin.Cfg.Save();
        }
    }

    public static void BeginFrame()
    {
        Targets.Clear();
        animTime += ImGui.GetIO().DeltaTime;
    }

    public static void RegisterTarget(string key)
    {
        if (!IsActive) return;
        Targets[key] = (ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
    }

    public static void Draw(Plugin plugin)
    {
        if (!IsActive) return;
        if (!plugin.MainWindow.IsOpen && !plugin.ConfigWindow.IsOpen) return;

        var step = Steps[Math.Clamp(StepIndex, 0, Steps.Length - 1)];

        // Sync ConfigWindow open state & active tab whenever the step changes
        if (lastAppliedStep != StepIndex)
        {
            lastAppliedStep = StepIndex;
            if (!string.IsNullOrEmpty(step.ConfigTab))
            {
                if (!plugin.ConfigWindow.IsOpen)
                {
                    plugin.ConfigWindow.IsOpen = true;
                    openedConfigByTutorial = true;
                }
                plugin.ConfigWindow.SelectTabByName(step.ConfigTab);
                bringToFrontFrames = 3;
            }
            else if (openedConfigByTutorial)
            {
                plugin.ConfigWindow.IsOpen = false;
                openedConfigByTutorial = false;
                bringToFrontFrames = 2;
            }
        }

        var vp = ImGui.GetMainViewport();
        var vpPos = vp.Pos;
        var vpSize = vp.Size;

        var hasHole = false;
        Vector2 holeMin = default;
        Vector2 holeMax = default;

        if (!string.IsNullOrEmpty(step.TargetKey) && Targets.TryGetValue(step.TargetKey, out var rawRect))
        {
            const float pad = 6f;
            holeMin = new Vector2(MathF.Max(vpPos.X, rawRect.Min.X - pad), MathF.Max(vpPos.Y, rawRect.Min.Y - pad));
            holeMax = new Vector2(MathF.Min(vpPos.X + vpSize.X, rawRect.Max.X + pad), MathF.Min(vpPos.Y + vpSize.Y, rawRect.Max.Y + pad));
            hasHole = (holeMax.X - holeMin.X) >= 8f && (holeMax.Y - holeMin.Y) >= 8f;
        }

        var forceFront = bringToFrontFrames > 0;
        var scrimCol = ImGui.GetColorU32(new Vector4(0.03f, 0.01f, 0.09f, 0.72f));
        if (hasHole)
        {
            DrawScrimBlocker("##FfTutTop", vpPos, new Vector2(vpSize.X, MathF.Max(0f, holeMin.Y - vpPos.Y)), scrimCol, forceFront);
            DrawScrimBlocker("##FfTutBot", new Vector2(vpPos.X, holeMax.Y), new Vector2(vpSize.X, MathF.Max(0f, (vpPos.Y + vpSize.Y) - holeMax.Y)), scrimCol, forceFront);
            DrawScrimBlocker("##FfTutLeft", new Vector2(vpPos.X, holeMin.Y), new Vector2(MathF.Max(0f, holeMin.X - vpPos.X), holeMax.Y - holeMin.Y), scrimCol, forceFront);
            DrawScrimBlocker("##FfTutRight", new Vector2(holeMax.X, holeMin.Y), new Vector2(MathF.Max(0f, (vpPos.X + vpSize.X) - holeMax.X), holeMax.Y - holeMin.Y), scrimCol, forceFront);

            var fg = ImGui.GetForegroundDrawList();
            var pulse = 0.5f + 0.5f * MathF.Sin(animTime * 5.0f);
            fg.AddRect(holeMin - new Vector2(3f, 3f), holeMax + new Vector2(3f, 3f),
                ImGui.GetColorU32(new Vector4(1f, 0.90f, 0f, 0.28f + pulse * 0.28f)), 10f, ImDrawFlags.None, 5f);
            fg.AddRect(holeMin, holeMax, ImGui.GetColorU32(Styling.BrandYellow), 8f, ImDrawFlags.None, 2.5f);
        }
        else
        {
            DrawScrimBlocker("##FfTutFull", vpPos, vpSize, scrimCol, forceFront);
        }

        const float cardW = 470f;
        var cardEstH = step.IsLanguageChoice ? 255f : 250f;
        var cardPos = ComputeGuideCardPos(vpPos, vpSize, hasHole, holeMin, holeMax, cardW, cardEstH);

        using var style = Styling.PushWindowStyle();
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.095f, 0.022f, 0.205f, 1.00f));
        ImGui.PushStyleColor(ImGuiCol.Border, Styling.BrandYellow);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 2.0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(16f, 14f));

        ImGui.SetNextWindowPos(cardPos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(cardW, 0f), ImGuiCond.Always);
        if (forceFront)
        {
            ImGui.SetNextWindowFocus();
            bringToFrontFrames--;
        }

        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize;

        if (ImGui.Begin("##FateFrenzyTutorialCard", flags))
        {
            var sectionTag = string.IsNullOrEmpty(step.ConfigTab)
                ? T($"GUIDE  •  Step {StepIndex + 1} / {Steps.Length}", $"GUIA  •  Passo {StepIndex + 1} / {Steps.Length}")
                : T($"SETTINGS GUIDE  •  Step {StepIndex + 1} / {Steps.Length}", $"GUIA DE CONFIGURAÇÕES  •  Passo {StepIndex + 1} / {Steps.Length}");
            ImGui.TextColored(Styling.AccentVioletSoft, sectionTag);
            ImGui.Spacing();

            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + cardW - 32f);
            ImGui.TextColored(Styling.BrandYellow, T(step.TitleEn, step.TitlePt));
            ImGui.Spacing();
            ImGui.TextColored(Styling.TextStrong, T(step.BodyEn, step.BodyPt));
            ImGui.PopTextWrapPos();

            if (step.IsLanguageChoice)
            {
                ImGui.Spacing();
                var langBtnW = (cardW - 40f) * 0.5f;
                var isEn = !IsPt;
                if (isEn)
                {
                    ImGui.PushStyleColor(ImGuiCol.Button, Styling.BrandYellow);
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Styling.BrandYellowSoft);
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.08f, 0.03f, 0.14f, 1f));
                }
                if (ImGui.Button("English", new Vector2(langBtnW, 28f)))
                {
                    plugin.Configuration.TutorialLanguage = "en";
                    plugin.Configuration.Save();
                }
                if (isEn) ImGui.PopStyleColor(3);

                ImGui.SameLine(0, 8f);

                var isPt = IsPt;
                if (isPt)
                {
                    ImGui.PushStyleColor(ImGuiCol.Button, Styling.BrandYellow);
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Styling.BrandYellowSoft);
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.08f, 0.03f, 0.14f, 1f));
                }
                if (ImGui.Button("Português (BR)", new Vector2(langBtnW, 28f)))
                {
                    plugin.Configuration.TutorialLanguage = "pt";
                    plugin.Configuration.Save();
                }
                if (isPt) ImGui.PopStyleColor(3);
            }

            if (step.IsFinal)
            {
                ImGui.Spacing();
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.49f, 0.23f, 0.93f, 1f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.58f, 0.33f, 1.00f, 1f));
                if (ImGui.Button("♥ Patreon", new Vector2(96, 28)))
                    UrlActions.OpenInBrowser(PatreonUrl);
                ImGui.PopStyleColor(2);

                ImGui.SameLine(0, 6);
                ImGui.PushStyleColor(ImGuiCol.Button, Styling.BrandYellow);
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Styling.BrandYellowSoft);
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.08f, 0.03f, 0.14f, 1f));
                if (ImGui.Button("♥ Ko-Fi", new Vector2(86, 28)))
                    UrlActions.OpenInBrowser(KofiUrl);
                ImGui.PopStyleColor(3);

                ImGui.SameLine(0, 6);
                if (ImGui.Button("GitHub", new Vector2(82, 28)))
                    UrlActions.OpenInBrowser(GithubUrl);

                ImGui.SameLine(0, 6);
                if (ImGui.Button(T("Report Bug", "Reportar Bug"), new Vector2(114, 28)))
                    UrlActions.OpenInBrowser(GithubUrl + "/issues/new");
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            var footerW = ImGui.GetContentRegionAvail().X;
            const float backW = 86f;
            const float nextW = 112f;
            const float gap = 8f;

            if (ImGui.Button(T("Skip", "Pular"), new Vector2(80f, 28f)))
                Stop(plugin, markCompleted: true);

            var rightStart = ImGui.GetCursorPosX() + footerW - (backW + nextW + gap);
            ImGui.SameLine(MathF.Max(104f, rightStart));

            ImGui.BeginDisabled(StepIndex <= 0);
            if (ImGui.Button(T("< Back", "< Voltar"), new Vector2(backW, 28f)))
                GoToStep(StepIndex - 1);
            ImGui.EndDisabled();

            ImGui.SameLine(0, gap);

            var nextLabel = step.IsLanguageChoice
                ? T("Start >", "Começar >")
                : step.IsFinal
                    ? T("Finish ♥", "Concluir ♥")
                    : T("Next >", "Próximo >");
            ImGui.PushStyleColor(ImGuiCol.Button, Styling.BrandYellow);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Styling.BrandYellowSoft);
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.08f, 0.03f, 0.14f, 1f));
            if (ImGui.Button(nextLabel, new Vector2(nextW, 28f)))
            {
                if (step.IsFinal) Stop(plugin, markCompleted: true);
                else GoToStep(StepIndex + 1);
            }
            ImGui.PopStyleColor(3);
        }
        ImGui.End();

        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(2);
    }

    private static void GoToStep(int newIndex)
    {
        StepIndex = Math.Clamp(newIndex, 0, Steps.Length - 1);
        bringToFrontFrames = 2;
    }

    private static void DrawScrimBlocker(string id, Vector2 pos, Vector2 size, uint col, bool forceFront)
    {
        if (size.X <= 1f || size.Y <= 1f) return;
        ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        if (forceFront) ImGui.SetNextWindowFocus();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, ImGui.ColorConvertU32ToFloat4(col));

        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBringToFrontOnFocus;
        if (!forceFront) flags |= ImGuiWindowFlags.NoFocusOnAppearing;

        ImGui.Begin(id, flags);
        ImGui.End();

        ImGui.PopStyleColor(1);
        ImGui.PopStyleVar(3);
    }

    private static Vector2 ComputeGuideCardPos(Vector2 vpPos, Vector2 vpSize, bool hasHole, Vector2 holeMin, Vector2 holeMax, float cardW, float cardH)
    {
        if (!hasHole)
            return new Vector2(vpPos.X + (vpSize.X - cardW) * 0.5f, vpPos.Y + (vpSize.Y - cardH) * 0.5f);

        const float gap = 18f;
        const float margin = 16f;
        var vpRight = vpPos.X + vpSize.X;
        var vpBottom = vpPos.Y + vpSize.Y;

        Vector2 pos;
        if (holeMax.Y + gap + cardH <= vpBottom - margin)
            pos = new Vector2(holeMin.X, holeMax.Y + gap);
        else if (holeMax.X + gap + cardW <= vpRight - margin)
            pos = new Vector2(holeMax.X + gap, holeMin.Y);
        else if (holeMin.X - gap - cardW >= vpPos.X + margin)
            pos = new Vector2(holeMin.X - gap - cardW, holeMin.Y);
        else
            pos = new Vector2(holeMin.X, holeMin.Y - gap - cardH);

        pos.X = Math.Clamp(pos.X, vpPos.X + margin, MathF.Max(vpPos.X + margin, vpRight - cardW - margin));
        pos.Y = Math.Clamp(pos.Y, vpPos.Y + margin, MathF.Max(vpPos.Y + margin, vpBottom - cardH - margin));
        return pos;
    }
}
