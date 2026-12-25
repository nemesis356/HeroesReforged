using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Il2CppCore.UILogic.Components;
using Il2CppCore.UILogic.Components.Figma;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine.UIElements;

[assembly: MelonInfo(typeof(HeroesReforged.Client.HeroesReforgedClientMod), "Heroes Reforged", "1.0.0", "Nemesis")]
[assembly: MelonGame("Ankama", "Dofus")]

namespace HeroesReforged.Client
{
    /// <summary>
    /// The hero mode's window on the client: the account's characters as cards, the one in the
    /// world -- the master -- first, then his heroes, then the others to connect beside him.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything is the server's (Jondo's Managers.Heroes): it asks the control API with the
    /// account's own session token, which the launcher hands the client as JONDO_PLAYER_TOKEN.
    /// The portraits are the server's too, drawn from the client's own bones as the launcher
    /// draws its team. The heroes themselves are played in the fights by the client as it is:
    /// their bar and their turns come to it as a summon's do.
    /// </para>
    /// <para>
    /// Opened and closed with Ctrl+Tab. Built from the client's own pieces, as Headhunters is.
    /// </para>
    /// </remarks>
    public class HeroesReforgedClientMod : MelonMod
    {
        private const string Api = "http://127.0.0.1:8888/api/";
        private const int Columns = 4;
        private const int MinRows = 2;
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        private static readonly ConcurrentQueue<Action> _toUnity = new ConcurrentQueue<Action>();

        private static string _token = "";
        private static string _language;

        private static JsonElement? _list;
        private static int _listCode = -1;
        private static bool _polling;
        private static float _nextPoll, _nextScan;

        private static readonly Dictionary<long, UnityEngine.Texture2D> _portraits = new Dictionary<long, UnityEngine.Texture2D>();
        private static readonly HashSet<long> _asked = new HashSet<long>();
        private static UnityEngine.Texture2D _glow;

        private static WindowFigma _window;
        private static ScrollView _scroll;
        private static VisualElement _grid;
        private static DofusLabel _footer;
        private static DofusLabel _say;
        private static float _rowHeight;
        private static float _pendingScrollY = -1f;

        public override void OnInitializeMelon()
        {
            _token = (Environment.GetEnvironmentVariable("JONDO_PLAYER_TOKEN")
                      ?? Environment.GetEnvironmentVariable("JONDO_CONTROL_TOKEN") ?? "").Trim();
            LoggerInstance.Msg(_token.Length > 0
                ? "[Heroes Reforged] Ready: Ctrl+Tab opens the hero mode."
                : "[Heroes Reforged] No session token from the launcher: the hero mode stays asleep.");
            if (_token.Length > 0) WatchActionBar();
            if (_token.Length > 0) WatchFightBuffs();
            if (_token.Length > 0) InstallInputGuard();
            if (_token.Length > 0) InstallEscapeGuard();
        }

        public override void OnUpdate()
        {
            if (_token.Length == 0) return;
            while (_toUnity.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception ex) { MelonLogger.Warning($"[Heroes Reforged] {ex.Message}"); }
            }

            long nowTicks = Environment.TickCount64;
            if (_reopenHeroUiTime > 0 && nowTicks >= _reopenHeroUiTime)
            {
                _reopenHeroUiTime = 0;
                if (_openUisToReopen.Count > 0)
                {
                    foreach (var uiType in _openUisToReopen.ToList())
                    {
                        TriggerMenuSlot(uiType);
                    }
                    _openUisToReopen.Clear();
                }
                if (_wasAppearanceOpen)
                {
                    _reopenAppearanceTime = nowTicks + 200;
                }
            }

            if (_reopenAppearanceTime > 0 && nowTicks >= _reopenAppearanceTime)
            {
                _reopenAppearanceTime = 0;
                _wasAppearanceOpen = false;
                ReopenAppearanceWindow();
            }

            // Asked all along, not only with the window open: the group panel shows the life of
            // the group, and the portraits are fetched ahead of the window's first opening.
            float now = UnityEngine.Time.unscaledTime;
            if (now >= _nextScan)
            {
                _nextScan = now + 1f;
                try { PutMenuButton(); } catch { }
                try { KeepPanelInSight(); } catch { }
                try { WatchLive(); } catch { }
                try { ReadTuning(); } catch { }
            }
            if (now >= _nextPoll && !_polling)
            {
                _nextPoll = now + (_window != null || _panel != null ? 3f : 8f);
                if (_listCode == 401) _nextPoll = now + 120f;
                Poll();
            }
            if (_escapePressed)
            {
                _escapePressed = false;
                CloseTopmost();
            }
            if (ShortcutPressed())
            {
                if (_window != null) Close();
                else Open();
            }
            else if (NextPressed() && !Typing())
            {
                // Pressed while a switch is on its way, the presses are kept: the next switch goes
                // that many further round the group at once, so Tab can be hit as fast as one likes.
                if (_switchBusy && now - _switchSince < 8f) _pendingTabs++;
                else SwitchBy(1, now);
            }
        }

        // A switch asked with Tab on its way -- until the group's list after it is read --, since
        // when, and the presses made meanwhile.
        private static bool _switchBusy;
        private static float _switchSince;
        private static int _pendingTabs;

        /// <summary>Which reading of the list is the latest asked: one asked before a switch is the old group's, and dropped.</summary>
        private static int _listAsked;

        /// <summary>
        /// Tab: the group's next taken in hand -- <paramref name="steps"/> further round it, in its
        /// order, round to the first after the last; whoever is fighting is passed over.
        /// </summary>
        private static void SwitchBy(int steps, float now)
        {
            if (!(_list is JsonElement list) || !Bool(list, "on") || !list.TryGetProperty("characters", out var all)) return;
            var group = all.EnumerateArray().Where(c => Bool(c, "master") || Bool(c, "hero")).ToList();
            int me = group.FindIndex(c => Bool(c, "master"));
            if (group.Count < 2 || me < 0 || Bool(group[me], "inFight")) return;
            steps %= group.Count;
            if (steps == 0) return;
            for (int more = 0; more < group.Count; more++)
            {
                int at = (me + steps + more) % group.Count;
                if (at == me) return;
                var next = group[at];
                if (Bool(next, "inFight")) continue;
                _switchBusy = true;
                _switchSince = now;
                TakeInHand(Long(next, "id"), Str(next, "name"), null);
                return;
            }
        }

        /// <summary>The group's list read after a switch: the presses kept meanwhile are played.</summary>
        private static void SwitchDone()
        {
            _switchBusy = false;
            int kept = _pendingTabs;
            _pendingTabs = 0;
            if (kept > 0) SwitchBy(kept, UnityEngine.Time.unscaledTime);
        }

        // ─── The words ───────────────────────────────────────────────────────────────────

        private static string Language
        {
            get
            {
                if (_language != null) return _language;
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i + 1 < args.Length; i++)
                    if (string.Equals(args[i], "--langCode", StringComparison.OrdinalIgnoreCase))
                        return _language = args[i + 1].Trim().ToLowerInvariant();
                return _language = "es";
            }
        }

        private static Dictionary<string, string> L(string es, string en, string fr)
            => new Dictionary<string, string> { ["es"] = es, ["en"] = en, ["fr"] = fr };

        private static readonly Dictionary<string, Dictionary<string, string>> Texts = new Dictionary<string, Dictionary<string, string>>
        {
            ["title"] = L("Modo Héroe", "Hero mode", "Mode Héros"),
            ["level"] = L("Niv. {0}", "Lvl. {0}", "Niv. {0}"),
            ["connected"] = L("{0} / {1} HÉROES CONECTADOS", "{0} / {1} HEROES CONNECTED", "{0} / {1} HÉROS CONNECTÉS"),
            ["connect"] = L("CONECTAR", "CONNECT", "CONNECTER"),
            ["disconnect"] = L("DESCONECTAR", "DISCONNECT", "DÉCONNECTER"),
            ["master"] = L("Tú", "You", "Vous"),
            ["busy"] = L("En juego en otro cliente", "Playing on another client", "En jeu sur un autre client"),
            ["fighting"] = L("En combate", "In a fight", "En combat"),
            ["off"] = L("El servidor no tiene activado el modo Héroe.", "The server has the hero mode off.", "Le serveur n'a pas activé le mode Héros."),
            ["world"] = L("Entra en el mundo con un personaje.", "Enter the world with a character.", "Entre dans le monde avec un personnage."),
            ["unreachable"] = L("No se puede hablar con el servidor.", "The server cannot be reached.", "Le serveur est injoignable."),
            ["loading"] = L("Preguntando al servidor...", "Asking the server...", "Demande au serveur..."),
            ["hint"] = L("Tus héroes combaten a tu lado: los juegas tú en sus turnos.", "Your heroes fight at your side: you play them in their turns.",
                         "Vos héros combattent à vos côtés : vous les jouez à leur tour."),
            ["error.full"] = L("Ya tienes todos los héroes que permite el servidor.", "You already have as many heroes as the server allows.",
                               "Vous avez déjà autant de héros que le serveur le permet."),
            ["error.online"] = L("Ese personaje está en juego en otro cliente.", "That character is playing on another client.",
                                 "Ce personnage est en jeu sur un autre client."),
            ["error.fight"] = L("No se puede durante un combate.", "Not during a fight.", "Impossible pendant un combat."),
            ["error.already"] = L("Ese personaje ya es un héroe.", "That character is a hero already.", "Ce personnage est déjà un héros."),
            ["error.off"] = L("El servidor no tiene activado el modo Héroe.", "The server has the hero mode off.", "Le serveur n'a pas activé le mode Héros."),
            ["error.none"] = L("No se puede desconectar ahora.", "It cannot be disconnected now.", "Impossible de le déconnecter maintenant."),
            ["error"] = L("No se ha podido.", "It could not be done.", "Cela n'a pas pu se faire."),
            ["hint.quests"] = L("Compartir misiones", "Share quest progress", "Partager la progression des quêtes"),
            ["quests.behind"] = L("No ha seguido:", "Did not follow:", "N'a pas suivi :"),
            ["quests.line"] = L("• {0}: {1}", "• {0}: {1}", "• {0} : {1}"),
            ["quests.why.elsewhere"] = L("no estaba en tu mapa", "not on your map", "pas sur ta carte"),
            ["quests.why.infight"] = L("estaba en combate", "in a fight", "en combat"),
            ["quests.why.notinthefight"] = L("no ganó ese combate contigo", "not among the winners of that fight", "n'a pas gagné ce combat avec toi"),
            ["quests.why.missingitems"] = L("le faltan {0} × {1}", "{0} × {1} missing", "il manque {0} × {1}"),
            ["quests.why.notshared"] = L("paso que no se comparte (objetos, kamas o viaje)", "step not shared (items, kamas or travel)", "étape non partagée (objets, kamas ou voyage)"),
            ["quests.why.notstarted"] = L("no tiene la misión", "quest not started", "n'a pas la quête"),
            ["quests.why.behind"] = L("no estaba en el mismo paso", "not on the same step", "pas à la même étape"),
            ["quests.why.requirements"] = L("no cumple las condiciones", "conditions not met", "ne remplit pas les conditions"),
            ["alert.title"] = L("Un héroe no ha seguido", "A hero did not follow", "Un héros n'a pas suivi"),
            ["alert.line"] = L("{0} — {1}: {2}", "{0} — {1}: {2}", "{0} — {1} : {2}"),
            ["alert.after"] = L("Su botón de misiones queda en rojo hasta que se ponga al día.",
                                "His quests button stays red until he has caught up.",
                                "Son bouton des quêtes reste rouge tant qu'il n'a pas rattrapé son retard."),
            ["alert.ok"] = L("ENTENDIDO", "GOT IT", "COMPRIS"),
            ["hint.auto"] = L("Pase automático del turno", "Automatic turn pass", "Passage automatique du tour"),
            ["hint.loot"] = L("Destinatario del botín", "Loot recipient", "Destinataire du butin"),
            ["hint.play"] = L("Tomar el control de este personaje", "Take control of this character", "Prendre la main sur ce personnage"),
            ["hint.fold"] = L("Plegar / desplegar el grupo", "Fold / unfold the group", "Replier / déplier le groupe"),
            ["hint.window"] = L("Modo Héroe", "Hero mode", "Mode Héros"),
            ["card.class"] = L("Clase", "Class", "Classe"),
            ["card.level"] = L("Nivel", "Level", "Niveau"),
            ["card.prospecting"] = L("Prospección", "Prospecting", "Prospection"),
            ["card.life"] = L("PV", "HP", "PV"),
            ["card.initiative"] = L("Iniciativa", "Initiative", "Initiative"),
            ["card.wisdom"] = L("Sabiduría", "Wisdom", "Sagesse"),
            ["hint.bag"] = L("Inventario", "Inventory", "Inventaire"),
            ["hint.stats"] = L("Características", "Characteristics", "Caractéristiques"),
            ["hint.spells"] = L("Hechizos", "Spells", "Sorts"),
            ["equipped"] = L("EQUIPADO", "WORN", "ÉQUIPÉ"),
            ["bagged"] = L("BOLSA", "BAG", "SAC"),
            ["nothing"] = L("Nada.", "Nothing.", "Rien."),
            ["spellLevel"] = L("nivel {0}", "level {0}", "niveau {0}"),
            ["stat.level"] = L("Nivel", "Level", "Niveau"),
            ["stat.xp"] = L("Experiencia", "Experience", "Expérience"),
            ["stat.life"] = L("Vida", "Life", "Vie"),
            ["stat.ap"] = L("PA", "AP", "PA"),
            ["stat.mp"] = L("PM", "MP", "PM"),
            ["stat.initiative"] = L("Iniciativa", "Initiative", "Initiative"),
            ["stat.prospecting"] = L("Prospección", "Prospecting", "Prospection"),
            ["stat.wisdom"] = L("Sabiduría", "Wisdom", "Sagesse"),
            ["stat.strength"] = L("Fuerza", "Strength", "Force"),
            ["stat.intelligence"] = L("Inteligencia", "Intelligence", "Intelligence"),
            ["stat.chance"] = L("Suerte", "Chance", "Chance"),
            ["stat.agility"] = L("Agilidad", "Agility", "Agilité"),
            ["stat.vitality"] = L("Vitalidad", "Vitality", "Vitalité"),
            ["stat.range"] = L("Alcance", "Range", "Portée"),
            ["stat.power"] = L("Potencia", "Power", "Puissance"),
            ["stat.critical"] = L("Críticos", "Critical", "Coups critiques"),
            ["stat.summons"] = L("Invocaciones", "Summons", "Invocations"),
            ["stat.resist"] = L("Resistencias", "Resistances", "Résistances"),
            ["stat.resistValues"] = L("Neutral {0}% · Tierra {1}% · Fuego {2}% · Agua {3}% · Aire {4}%",
                                      "Neutral {0}% · Earth {1}% · Fire {2}% · Water {3}% · Air {4}%",
                                      "Neutre {0}% · Terre {1}% · Feu {2}% · Eau {3}% · Air {4}%"),
            ["stat.points"] = L("Puntos por repartir", "Points to spend", "Points à répartir"),
            ["stat.kamas"] = L("Kamas", "Kamas", "Kamas"),
        };

        private static string T(string key, params object[] values)
        {
            if (!Texts.TryGetValue(key, out var byLanguage)) return key;
            string text = byLanguage.TryGetValue(Language, out var own) ? own : byLanguage["en"];
            return values.Length == 0 ? text : string.Format(CultureInfo.InvariantCulture, text, values);
        }

        private static readonly Dictionary<int, string[]> Classes = new Dictionary<int, string[]>
        {
            [1] = new[] { "Feca", "Feca", "Féca" }, [2] = new[] { "Osamodas", "Osamodas", "Osamodas" },
            [3] = new[] { "Anutrof", "Enutrof", "Enutrof" }, [4] = new[] { "Sram", "Sram", "Sram" },
            [5] = new[] { "Xelor", "Xelor", "Xélor" }, [6] = new[] { "Zurcarák", "Ecaflip", "Ecaflip" },
            [7] = new[] { "Aniripsa", "Eniripsa", "Eniripsa" }, [8] = new[] { "Yopuka", "Iop", "Iop" },
            [9] = new[] { "Ocra", "Cra", "Crâ" }, [10] = new[] { "Sadida", "Sadida", "Sadida" },
            [11] = new[] { "Sacrógrito", "Sacrier", "Sacrieur" }, [12] = new[] { "Pandawa", "Pandawa", "Pandawa" },
            [13] = new[] { "Tymador", "Rogue", "Roublard" }, [14] = new[] { "Zobal", "Masqueraider", "Zobal" },
            [15] = new[] { "Steamer", "Foggernaut", "Steamer" }, [16] = new[] { "Selatrop", "Eliotrope", "Eliotrope" },
            [17] = new[] { "Hipermago", "Huppermage", "Huppermage" }, [18] = new[] { "Uginak", "Ouginak", "Ouginak" },
            [20] = new[] { "Forjalanza", "Forgelance", "Forgelance" },
        };

        private static string ClassOf(int breed)
            => Classes.TryGetValue(breed, out var names) ? names[Language == "fr" ? 2 : Language == "en" ? 1 : 0] : "";

        // ─── The server ──────────────────────────────────────────────────────────────────

        private static async Task<(int Code, JsonElement? Body)> AskAsync(string route, Dictionary<string, object> body = null)
        {
            body ??= new Dictionary<string, object>();
            body["token"] = _token;
            try
            {
                using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                using var response = await _http.PostAsync(Api + route, content);
                string text = await response.Content.ReadAsStringAsync();
                JsonElement? parsed = null;
                try { parsed = JsonDocument.Parse(text).RootElement.Clone(); } catch { }
                return ((int)response.StatusCode, parsed);
            }
            catch
            {
                return (0, null);
            }
        }

        private static void Poll()
        {
            _polling = true;
            int asked = ++_listAsked;
            Task.Run(async () =>
            {
                var (code, body) = await AskAsync("heroes/list");
                _toUnity.Enqueue(() =>
                {
                    // Asked before a later one -- a switch's --: the old group's, dropped.
                    if (asked != _listAsked) return;
                    _polling = false;
                    _listCode = code;
                    _list = code == 200 ? body : null;
                    if (_list is JsonElement l && l.TryGetProperty("characters", out var all))
                        foreach (var one in all.EnumerateArray()) AskPortrait(Long(one, "id"));
                    Render();
                    try { RenderPanel(); } catch (Exception ex) { MelonLogger.Warning($"[Heroes Reforged] The group panel: {ex.Message}"); }
                    try { WatchQuestLags(); } catch (Exception ex) { MelonLogger.Warning($"[Heroes Reforged] The quest alert: {ex.Message}"); }
                    try { MasterChanged(); } catch (Exception ex) { MelonLogger.Warning($"[Heroes Reforged] The inventory's character: {ex.Message}"); }
                    if (_switchBusy && _switchListed) { _switchListed = false; SwitchDone(); }
                });
            });
        }

        /// <summary>True once a switch has answered and the list after it is being read.</summary>
        private static bool _switchListed;

        private static long _masterBefore;
        private enum HeroUiType
        {
            CharacterSheet,
            Inventory,
            Spells,
            Cosmetics
        }

        private static readonly HashSet<HeroUiType> _openUisToReopen = new HashSet<HeroUiType>();
        private static long _reopenHeroUiTime;
        private static bool _wasAppearanceOpen;
        private static long _reopenAppearanceTime;

        private static void FindOpenFigmaWindows(VisualElement root, List<WindowFigma> list)
        {
            if (root == null) return;
            var wf = root.TryCast<WindowFigma>();
            if (wf != null)
            {
                if (wf.panel != null && wf.resolvedStyle.display != DisplayStyle.None && wf.resolvedStyle.visibility == Visibility.Visible)
                {
                    list.Add(wf);
                }
                return;
            }
            for (int i = 0; i < Kids(root); i++)
            {
                FindOpenFigmaWindows(Kid(root, i), list);
            }
        }

        private static void RecordAndCloseOpenHeroUis()
        {
            _openUisToReopen.Clear();
            _wasAppearanceOpen = false;
            try
            {
                var documents = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIDocument>());
                var openWindows = new List<WindowFigma>();
                for (int i = 0; i < documents.Length; i++)
                {
                    var root = documents[i]?.TryCast<UIDocument>()?.rootVisualElement;
                    if (root != null) FindOpenFigmaWindows(root, openWindows);
                }

                foreach (var wf in openWindows)
                {
                    string name = wf.name ?? "";
                    string shortcut = wf.shortcutValue ?? "";
                    HeroUiType? detected = null;

                    if (name.IndexOf("Appearance", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        detected = HeroUiType.Cosmetics;
                        _wasAppearanceOpen = true;
                    }
                    else if (name.IndexOf("StatSheet", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("CharacterSheet", StringComparison.OrdinalIgnoreCase) >= 0 || shortcut == "C")
                        detected = HeroUiType.CharacterSheet;
                    else if (name.IndexOf("Cosmetic", StringComparison.OrdinalIgnoreCase) >= 0 || shortcut == "O")
                        detected = HeroUiType.Cosmetics;
                    else if (name.IndexOf("Equipment", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Inventory", StringComparison.OrdinalIgnoreCase) >= 0 || shortcut == "I")
                        detected = HeroUiType.Inventory;
                    else if (name.IndexOf("PlayerSpell", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Spell", StringComparison.OrdinalIgnoreCase) >= 0 || shortcut == "S")
                        detected = HeroUiType.Spells;

                    if (detected.HasValue)
                    {
                        _openUisToReopen.Add(detected.Value);
                        try
                        {
                            wf.closeButton?.InvokeSimulateSingleClick(null);
                            MelonLogger.Msg($"[Heroes Reforged] Auto-refresh: closed open UI {detected.Value} on hero switch.");
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[Heroes Reforged] Error detecting open UIs: {ex.Message}");
            }
        }

        private static void ReopenAppearanceWindow()
        {
            try
            {
                var documents = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIDocument>());
                for (int i = 0; i < documents.Length; i++)
                {
                    var root = documents[i]?.TryCast<UIDocument>()?.rootVisualElement;
                    if (root == null) continue;
                    var btnApp = root.Q<DofusButtonCustom>("btnAppearance");
                    if (btnApp != null)
                    {
                        btnApp.InvokeSimulateSingleClick(null);
                        MelonLogger.Msg("[Heroes Reforged] Auto-refresh: reopened Appearance window on hero switch.");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[Heroes Reforged] Error reopening appearance window: {ex.Message}");
            }
        }

        private static bool MatchSlotUi(Il2CppCore.UILogic.Components.Slots.Slot slot, HeroUiType type)
        {
            if (slot == null) return false;
            string tooltip = slot.tooltip ?? "";
            string img = slot.imageUrl ?? "";
            string name = slot.name ?? "";

            switch (type)
            {
                case HeroUiType.CharacterSheet:
                    return tooltip.Contains("(C)") || tooltip.IndexOf("caracter", StringComparison.OrdinalIgnoreCase) >= 0
                           || tooltip.IndexOf("character", StringComparison.OrdinalIgnoreCase) >= 0
                           || img.IndexOf("character", StringComparison.OrdinalIgnoreCase) >= 0
                           || name.IndexOf("character", StringComparison.OrdinalIgnoreCase) >= 0;

                case HeroUiType.Inventory:
                    return tooltip.Contains("(I)") || tooltip.IndexOf("invent", StringComparison.OrdinalIgnoreCase) >= 0
                           || img.IndexOf("inventory", StringComparison.OrdinalIgnoreCase) >= 0
                           || name.IndexOf("inventory", StringComparison.OrdinalIgnoreCase) >= 0;

                case HeroUiType.Spells:
                    return tooltip.Contains("(S)") || tooltip.IndexOf("hechizo", StringComparison.OrdinalIgnoreCase) >= 0
                           || tooltip.IndexOf("spell", StringComparison.OrdinalIgnoreCase) >= 0
                           || tooltip.IndexOf("sort", StringComparison.OrdinalIgnoreCase) >= 0
                           || img.IndexOf("spell", StringComparison.OrdinalIgnoreCase) >= 0
                           || name.IndexOf("spell", StringComparison.OrdinalIgnoreCase) >= 0;

                case HeroUiType.Cosmetics:
                    return tooltip.Contains("(O)") || tooltip.IndexOf("cosmetic", StringComparison.OrdinalIgnoreCase) >= 0
                           || tooltip.IndexOf("apariencia", StringComparison.OrdinalIgnoreCase) >= 0
                           || tooltip.IndexOf("atuendo", StringComparison.OrdinalIgnoreCase) >= 0
                           || img.IndexOf("cosmetic", StringComparison.OrdinalIgnoreCase) >= 0
                           || name.IndexOf("cosmetic", StringComparison.OrdinalIgnoreCase) >= 0
                           || img.IndexOf("appearance", StringComparison.OrdinalIgnoreCase) >= 0
                           || name.IndexOf("appearance", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            return false;
        }

        private static void TriggerMenuSlot(HeroUiType type)
        {
            try
            {
                var documents = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIDocument>());
                var grids = new List<VisualElement>();
                for (int i = 0; i < documents.Length; i++)
                {
                    var root = documents[i]?.TryCast<UIDocument>()?.rootVisualElement;
                    if (root != null) GridsUnder(root, grids);
                }
                grids = grids.Where(g => g.panel != null && g.resolvedStyle.display != DisplayStyle.None
                                         && g.resolvedStyle.visibility == Visibility.Visible && g.worldBound.width > 4f).ToList();
                var main = grids.FirstOrDefault(g => g.name == "gd_btnUis");
                var additional = grids.FirstOrDefault(g => g.name == "gd_additionalBtns");

                var slotList = new List<Il2CppCore.UILogic.Components.Slots.Slot>();
                void CollectSlots(VisualElement grid)
                {
                    if (grid == null) return;
                    for (int i = 0; i < Kids(grid); i++)
                    {
                        var s = Kid(grid, i).TryCast<Il2CppCore.UILogic.Components.Slots.Slot>();
                        if (s != null) slotList.Add(s);
                    }
                }
                CollectSlots(main);
                CollectSlots(additional);

                foreach (var s in slotList)
                {
                    if (MatchSlotUi(s, type))
                    {
                        s.OnClick(null);
                        MelonLogger.Msg($"[Heroes Reforged] Auto-refresh: reopened UI {type} via menu slot.");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[Heroes Reforged] Error reopening UI {type}: {ex.Message}");
            }
        }

        /// <summary>
        /// The character played has changed (a switch): the game's windows left open through it
        /// -- the inventory -- go on drawing the one played before, their displayer never told of
        /// another. Each of the game's displayers standing in such a window is given the new look.
        /// </summary>
        private static void MasterChanged()
        {
            if (!(_list is JsonElement list) || !list.TryGetProperty("characters", out var all)) return;
            long id = 0;
            foreach (var c in all.EnumerateArray())
                if (Bool(c, "master")) id = Long(c, "id");
            if (id == 0) return;
            bool changed = _masterBefore != 0 && _masterBefore != id;
            _masterBefore = id;
            if (!changed) return;
            RecordAndCloseOpenHeroUis();
            _reopenHeroUiTime = Environment.TickCount64 + 250;
            // OnCharacterChanged was confirmed absent in JondoFix.dll 3.8.2.5; kept as safe no-op.
            try
            {
                Type.GetType("JondoFix.ColorPalettePatch, JondoFix")?.GetMethod("OnCharacterChanged")?.Invoke(null, null);
            }
            catch { }
        }

        private static void AskPortrait(long id)
        {
            if (!_asked.Add(id)) return;
            Task.Run(async () =>
            {
                var (code, body) = await AskAsync("heroes/portrait", new Dictionary<string, object> { ["id"] = id });
                if (code != 200 || body is not JsonElement b) return;
                string png = Str(b, "png");
                if (png.Length == 0) return;
                byte[] bytes;
                try { bytes = Convert.FromBase64String(png); } catch { return; }
                _toUnity.Enqueue(() =>
                {
                    var texture = new UnityEngine.Texture2D(2, 2);
                    if (!UnityEngine.ImageConversion.LoadImage(texture, bytes)) return;
                    texture.hideFlags = UnityEngine.HideFlags.DontUnloadUnusedAsset;
                    _portraits[id] = texture;
                    Render();
                    try { RenderPanel(); } catch { }
                });
            });
        }

        private static void Act(string route, long id, Dictionary<string, object> more = null)
        {
            Say("");
            var ask = more ?? new Dictionary<string, object>();
            ask["id"] = id;
            Task.Run(async () =>
            {
                var (code, body) = await AskAsync(route, ask);
                _toUnity.Enqueue(() =>
                {
                    if (code == 0) Say(T("unreachable"));
                    else if (code != 200)
                    {
                        string why = body is JsonElement b ? Str(b, "error") : "";
                        Say(Texts.ContainsKey("error." + why) ? T("error." + why) : T("error"));
                    }
                    Poll();
                });
            });
        }

        private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        private static long Long(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
        private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        // ─── The window ──────────────────────────────────────────────────────────────────

        private static void Open()
        {
            try
            {
                var layer = FindLayer();
                if (layer == null) return;
                InstallInputGuard();
                float w = layer.resolvedStyle.width, h = layer.resolvedStyle.height;
                float width = float.IsNaN(w) || w <= 0 ? 1060f : Math.Min(1060f, w - 40f);
                float height = float.IsNaN(h) || h <= 0 ? 780f : Math.Min(780f, h - 40f);

                var window = new WindowFigma(true, T("title") + "   Ctrl + Tab", "", true);
                window.showCloseButton = true;
                window.name = "JondoHeroesReforged";
                window.style.position = new StyleEnum<Position>(Position.Absolute);
                window.style.width = new StyleLength(width);
                window.style.height = new StyleLength(height);
                window.style.left = new StyleLength(float.IsNaN(w) || w <= 0 ? 150f : Math.Max(0f, (w - width) / 2f));
                window.style.top = new StyleLength(float.IsNaN(h) || h <= 0 ? 60f : Math.Max(0f, (h - height) / 2f));

                var body = new VisualElement();
                body.style.flexGrow = new StyleFloat(1f);
                body.style.flexBasis = new StyleLength(0f);
                body.style.minHeight = new StyleLength(0f);
                body.style.paddingLeft = new StyleLength(16f);
                body.style.paddingRight = new StyleLength(16f);
                body.style.paddingTop = new StyleLength(12f);
                body.style.paddingBottom = new StyleLength(4f);
                _scroll = new ScrollView(ScrollViewMode.Vertical);
                _scroll.style.flexGrow = new StyleFloat(1f);
                _scroll.style.flexBasis = new StyleLength(0f);
                _scroll.style.minHeight = new StyleLength(0f);
                _scroll.verticalScrollerVisibility = ScrollerVisibility.Auto;
                _scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
                _scroll.mouseWheelScrollSize = Tune("scrollStep", 48f);
                StyleHeroScrollbar(_scroll);
                _grid = new VisualElement();
                _grid.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Column);
                _grid.style.flexShrink = new StyleFloat(0f);
                _grid.style.width = new StyleLength(new Length(100f, LengthUnit.Percent));
                _scroll.Add(_grid);
                body.Add(_scroll);
                try
                {
                    _scroll.contentViewport?.RegisterCallback<GeometryChangedEvent>(
                        DelegateSupport.ConvertDelegate<EventCallback<GeometryChangedEvent>>(
                            new Action<GeometryChangedEvent>(_ => { UpdateRowHeights(); ApplyPendingScroll(); })),
                        TrickleDown.NoTrickleDown);
                }
                catch { }
                try
                {
                    _scroll.contentContainer?.RegisterCallback<GeometryChangedEvent>(
                        DelegateSupport.ConvertDelegate<EventCallback<GeometryChangedEvent>>(
                            new Action<GeometryChangedEvent>(_ => ApplyPendingScroll())),
                        TrickleDown.NoTrickleDown);
                }
                catch { }
                _say = Label("", 13f);
                _say.style.unityTextAlign = new StyleEnum<UnityEngine.TextAnchor>(UnityEngine.TextAnchor.MiddleCenter);
                _say.style.color = new StyleColor(Red);
                body.Add(_say);
                window.Add(body);

                var footer = new VisualElement();
                footer.style.height = new StyleLength(34f);
                footer.style.justifyContent = new StyleEnum<Justify>(Justify.Center);
                footer.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.36f, 0.36f, 0.52f, 0.9f));
                _footer = Label("", 13f);
                _footer.style.unityTextAlign = new StyleEnum<UnityEngine.TextAnchor>(UnityEngine.TextAnchor.MiddleCenter);
                _footer.style.color = new StyleColor(new UnityEngine.Color(0.80f, 0.80f, 0.90f, 1f));
                _footer.style.letterSpacing = new StyleLength(2f);
                _footer.style.marginBottom = new StyleLength(0f);
                footer.Add(_footer);
                window.Add(footer);

                layer.Add(window);
                window.BringToFront();
                KeepEvents(window);
                var close = window.header?.rightButton;
                if (close != null) close.add_Clicked(Do(Close));
                _window = window;
                _rowHeight = 0f;
                _pendingScrollY = -1f;
                _windowKey = null;
                Render();
                _nextPoll = 0f;
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[Heroes Reforged] The window could not be opened: {ex}");
                Close();
            }
        }

        private static void StyleHeroScrollbar(ScrollView scroll)
        {
            if (scroll == null) return;
            try
            {
                var scroller = scroll.verticalScroller;
                if (scroller == null) return;
                scroller.style.width = new StyleLength(12f);
                scroller.style.marginLeft = new StyleLength(4f);
                scroller.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.10f, 0.10f, 0.16f, 0.85f));
                Round(scroller, 4f);

                if (scroller.lowButton != null)
                {
                    scroller.lowButton.style.display = new StyleEnum<DisplayStyle>(DisplayStyle.None);
                    scroller.lowButton.style.height = new StyleLength(0f);
                }
                if (scroller.highButton != null)
                {
                    scroller.highButton.style.display = new StyleEnum<DisplayStyle>(DisplayStyle.None);
                    scroller.highButton.style.height = new StyleLength(0f);
                }
                if (scroller.slider != null)
                {
                    scroller.slider.style.flexGrow = new StyleFloat(1f);
                    scroller.slider.style.marginTop = new StyleLength(2f);
                    scroller.slider.style.marginBottom = new StyleLength(2f);
                    scroller.slider.style.minWidth = new StyleLength(10f);
                    scroller.slider.style.width = new StyleLength(10f);
                }

                var tracker = UQueryExtensions.Q(scroller, "unity-tracker", (string)null);
                if (tracker != null)
                {
                    tracker.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.13f, 0.14f, 0.22f, 0.9f));
                    tracker.style.borderTopWidth = tracker.style.borderBottomWidth = tracker.style.borderLeftWidth = tracker.style.borderRightWidth = new StyleFloat(0f);
                    Round(tracker, 4f);
                }

                var dragger = UQueryExtensions.Q(scroller, "unity-dragger", (string)null);
                if (dragger != null)
                {
                    dragger.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.42f, 0.43f, 0.60f, 0.95f));
                    dragger.style.minHeight = new StyleLength(32f);
                    dragger.style.borderTopWidth = dragger.style.borderBottomWidth = dragger.style.borderLeftWidth = dragger.style.borderRightWidth = new StyleFloat(0f);
                    Round(dragger, 4f);
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[Heroes Reforged] Scrollbar styling skipped: {ex.Message}");
            }
        }

        private static float RowHeight()
        {
            float vh = _scroll?.contentViewport?.resolvedStyle.height ?? 0f;
            if (!float.IsNaN(vh) && vh > 80f)
                return Math.Max(200f, (float)Math.Floor(vh / MinRows));
            float wh = _window?.resolvedStyle.height ?? 0f;
            if (!float.IsNaN(wh) && wh > 200f)
                return Math.Max(200f, (float)Math.Floor((wh - 116f) / MinRows));
            return 332f;
        }

        private static void UpdateRowHeights()
        {
            if (_grid == null || _scroll == null || _windowKey == null) return;
            float vh = _scroll.contentViewport?.resolvedStyle.height ?? 0f;
            if (float.IsNaN(vh) || vh <= 80f) return;
            float h = Math.Max(200f, (float)Math.Floor(vh / MinRows));
            if (Math.Abs(h - _rowHeight) < 1f) return;
            _rowHeight = h;
            for (int i = 0; i < _grid.childCount; i++)
            {
                var line = _grid.ElementAt(i);
                if (line != null) line.style.height = new StyleLength(h);
            }
        }

        private static float ClampScrollY(float y)
        {
            if (_scroll == null) return 0f;
            try
            {
                float viewH = _scroll.contentViewport?.resolvedStyle.height ?? 0f;
                float contentH = _scroll.contentContainer?.resolvedStyle.height ?? 0f;
                float maxY = Math.Max(0f, contentH - viewH);
                if (float.IsNaN(maxY) || float.IsInfinity(maxY)) maxY = Math.Max(0f, y);
                return Math.Max(0f, Math.Min(y, maxY));
            }
            catch
            {
                return Math.Max(0f, y);
            }
        }

        private static void ApplyPendingScroll()
        {
            if (_scroll == null || _pendingScrollY < 0f) return;
            try
            {
                float viewH = _scroll.contentViewport?.resolvedStyle.height ?? 0f;
                float contentH = _scroll.contentContainer?.resolvedStyle.height ?? 0f;
                if (float.IsNaN(viewH) || float.IsNaN(contentH) || viewH <= 1f || contentH <= 1f) return;
                _scroll.scrollOffset = new UnityEngine.Vector2(0f, ClampScrollY(_pendingScrollY));
                _pendingScrollY = -1f;
            }
            catch { }
        }

        private static void Close()
        {
            foreach (var kv in _live)
            {
                if (!kv.Key.StartsWith("card:", StringComparison.Ordinal)) continue;
                try { kv.Value.View?.TryCast<Il2CppCore.UILogic.EntityDisplay.AnimatedDisplayerComponent>()?.SetPause(true); } catch { }
            }
            try { _window?.RemoveFromHierarchy(); } catch { }
            _window = null;
            _scroll = null;
            _grid = null;
            _footer = null;
            _say = null;
            _windowKey = null;
            _rowHeight = 0f;
            _pendingScrollY = -1f;
        }

        private static void Say(string text, bool good = false)
        {
            if (_say == null) return;
            _say.text = text;
            _say.style.color = new StyleColor(good ? new UnityEngine.Color(0.56f, 0.93f, 0.56f, 1f) : Red);
        }

        /// <summary>The cards: the master, his heroes, the others of the account, scrollable past eight.</summary>
        private static void Render()
        {
            if (_grid == null) return;
            if (_listCode == -1 && _list == null) { _windowKey = null; _pendingScrollY = -1f; _grid.Clear(); _grid.Add(Label(T("loading"))); return; }
            if (_listCode == 0) { _windowKey = null; _pendingScrollY = -1f; _grid.Clear(); _grid.Add(Label(T("unreachable"))); return; }
            if (_list is not JsonElement list || !list.TryGetProperty("characters", out var characters))
            {
                _windowKey = null;
                _pendingScrollY = -1f;
                _grid.Clear();
                _grid.Add(Label(T("world")));
                return;
            }
            if (!Bool(list, "on")) { _windowKey = null; _pendingScrollY = -1f; _grid.Clear(); _grid.Add(Label(T("off"))); return; }

            int max = Int(list, "max");
            // Drawn again only when something in it changed: taken off and put back, the client's
            // displayers stop moving and the scroll resets.
            string key = Shape(list) + "|" + _portraits.Count;
            if (key == _windowKey && _grid.childCount > 0)
            {
                if (_footer != null) _footer.text = T("connected", Int(list, "connected"), 1 + max);
                return;
            }

            float savedScrollY = _scroll != null ? _scroll.scrollOffset.y : 0f;
            _windowKey = key;

            bool roomLeft = Int(list, "connected") < 1 + max;
            bool masterFighting = Bool(list, "inFight");
            var all = characters.EnumerateArray().ToList();

            var validIds = new HashSet<long>();
            foreach (var c in all) validIds.Add(Long(c, "id"));
            var staleKeys = new List<string>();
            foreach (var kv in _live)
            {
                if (!kv.Key.StartsWith("card:", StringComparison.Ordinal)) continue;
                if (!long.TryParse(kv.Key.Substring(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out long cardId)
                    || !validIds.Contains(cardId))
                    staleKeys.Add(kv.Key);
            }
            foreach (var stale in staleKeys)
            {
                Release(_live[stale].View);
                _live.Remove(stale);
            }

            _grid.Clear();
            int totalRows = Math.Max(MinRows, (all.Count + Columns - 1) / Columns);
            float rowH = RowHeight();
            _rowHeight = rowH;
            bool useEmptyBoxes = all.Count <= Columns * MinRows;
            for (int row = 0; row < totalRows; row++)
            {
                var line = new VisualElement();
                line.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
                line.style.flexShrink = new StyleFloat(0f);
                line.style.height = new StyleLength(rowH);
                line.style.width = new StyleLength(new Length(100f, LengthUnit.Percent));
                for (int column = 0; column < Columns; column++)
                {
                    int at = row * Columns + column;
                    if (at < all.Count) line.Add(Card(all[at], roomLeft, masterFighting));
                    else if (useEmptyBoxes) line.Add(Empty());
                    else line.Add(Spacer());
                }
                _grid.Add(line);
            }
            if (_footer != null) _footer.text = T("connected", Int(list, "connected"), 1 + max);
            if (savedScrollY > 0f && _scroll != null)
            {
                _pendingScrollY = savedScrollY;
                _scroll.scrollOffset = new UnityEngine.Vector2(0f, savedScrollY);
            }
        }

        /// <summary>A member's card lines out of the latest list, or null when he is not in it.</summary>
        private static List<(string Label, string Value)> CardLines(long id)
        {
            if (!(_list is JsonElement list) || !list.TryGetProperty("characters", out var all)) return null;
            foreach (var c in all.EnumerateArray()) if (Long(c, "id") == id) return CardLines(c);
            return null;
        }

        private static List<(string Label, string Value)> CardLines(JsonElement who) => new List<(string, string)>
        {
            (T("card.class"), ClassOf(Int(who, "breed"))),
            (T("card.level"), Int(who, "level").ToString()),
            (T("card.prospecting"), Int(who, "prospecting").ToString()),
            (T("card.life"), $"{Int(who, "life")} / {Int(who, "maxLife")}"),
            (T("card.initiative"), Int(who, "initiative").ToString()),
            (T("card.wisdom"), Int(who, "wisdom").ToString()),
        };

        /// <summary>Each member's life in the group panel, filled where it stands.</summary>
        private static readonly Dictionary<long, VisualElement> _fills = new Dictionary<long, VisualElement>();

        /// <summary>What the window's cards were last drawn from (Render).</summary>
        private static string _windowKey;

        /// <summary>
        /// What a drawing of the group depends on, the life and the characteristics left out: they
        /// change all along, and every drawing again starts the portraits' animations over.
        /// </summary>
        private static string Shape(JsonElement list)
        {
            var text = new System.Text.StringBuilder();
            text.Append(Int(list, "max")).Append('|').Append(Bool(list, "inFight")).Append('|').Append(Long(list, "lootTo"));
            if (list.TryGetProperty("characters", out var all))
                foreach (var c in all.EnumerateArray())
                    text.Append(';').Append(Long(c, "id")).Append(',').Append(Str(c, "name")).Append(',').Append(Int(c, "level"))
                        .Append(',').Append(Bool(c, "master")).Append(Bool(c, "hero")).Append(Bool(c, "busy")).Append(Bool(c, "inFight"))
                        .Append(Bool(c, "autoPass")).Append(',').Append(Bool(c, "questSync"))
                        // The quests he stayed behind in: the quests button turns red, and back.
                        .Append(',').Append(c.TryGetProperty("questLag", out var lag) ? lag.GetRawText() : "")
                        .Append(',').Append(Str(c, "look"));
            return text.ToString();
        }

        // ─── Live 3D portraits (3.8.2.5: AnimatedDisplayerComponent + WriteLook -> lrq) ──

        private static bool _liveBroken, _toldLive, _toldAlive, _toldRevive;
        private static int _liveWaits;
        private const string Seated = "AnimEmoteSit_Statique";
        private static readonly Dictionary<string, (string Key, VisualElement View)> _live
            = new Dictionary<string, (string, VisualElement)>();

        private static ulong ReadVarint(byte[] data, ref int pos, int end)
        {
            ulong result = 0;
            int shift = 0;
            while (pos < end)
            {
                byte b = data[pos++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
                if (shift >= 70) throw new FormatException("Protobuf varint overflow");
            }
            throw new FormatException("Truncated protobuf varint");
        }

        private static void SkipField(byte[] data, ref int pos, int end, int wireType)
        {
            switch (wireType)
            {
                case 0:
                    ReadVarint(data, ref pos, end);
                    break;
                case 1:
                    if (pos + 8 > end) throw new FormatException("Truncated fixed64 field");
                    pos += 8;
                    break;
                case 2:
                    int len = checked((int)ReadVarint(data, ref pos, end));
                    if (len < 0 || pos + len > end) throw new FormatException("Truncated length-delimited field");
                    pos += len;
                    break;
                case 5:
                    if (pos + 4 > end) throw new FormatException("Truncated fixed32 field");
                    pos += 4;
                    break;
                default:
                    throw new FormatException($"Unsupported protobuf wire type {wireType}");
            }
        }

        private static void ReadPackedOrVarintInts(byte[] data, ref int pos, int end, int wireType,
                                                   Il2CppGoogle.Protobuf.Collections.RepeatedField<int> target)
        {
            if (wireType == 0)
            {
                target.Add(unchecked((int)ReadVarint(data, ref pos, end)));
                return;
            }
            if (wireType != 2)
            {
                SkipField(data, ref pos, end, wireType);
                return;
            }
            int len = checked((int)ReadVarint(data, ref pos, end));
            int limit = pos + len;
            if (len < 0 || limit > end) throw new FormatException("Truncated packed int field");
            while (pos < limit)
                target.Add(unchecked((int)ReadVarint(data, ref pos, limit)));
        }

        private static Il2Cpp.lrx DecodeSubEntity(byte[] data, int start, int end)
        {
            var sub = new Il2Cpp.lrx();
            int pos = start;
            while (pos < end)
            {
                ulong tag = ReadVarint(data, ref pos, end);
                int field = (int)(tag >> 3);
                int wireType = (int)(tag & 0x7);
                if (field == 1 && wireType == 2)
                {
                    int len = checked((int)ReadVarint(data, ref pos, end));
                    int limit = pos + len;
                    if (len < 0 || limit > end) throw new FormatException("Truncated sub-entity look");
                    sub.ggtp = DecodeWriteLookToLrq(data, pos, limit);
                    pos = limit;
                }
                else if (field == 3 && wireType == 0)
                {
                    sub.ggtn = unchecked((int)ReadVarint(data, ref pos, end));
                }
                else if (field == 4 && wireType == 0)
                {
                    sub.ggto = unchecked((int)ReadVarint(data, ref pos, end));
                }
                else
                {
                    SkipField(data, ref pos, end, wireType);
                }
            }
            return sub;
        }

        /// <summary>
        /// Decodes the 3.8.2.5 server's CharacterLookBuilder.WriteLook wire format into the
        /// client's obfuscated Il2Cpp.lrq protobuf message whose field numbers differ.
        /// Server tags: 1=Colors, 2=LookType, 3=Bones, 5=Scales, 6=Skins, 7=SubEntities.
        /// SubEntity tags: 1=SubEntityLook, 3=BindingPointIndex, 4=BindingPointCategory.
        /// </summary>
        private static Il2Cpp.lrq DecodeWriteLookToLrq(byte[] data, int start, int end)
        {
            var proto = new Il2Cpp.lrq();
            int pos = start;
            while (pos < end)
            {
                ulong tag = ReadVarint(data, ref pos, end);
                int field = (int)(tag >> 3);
                int wireType = (int)(tag & 0x7);
                switch (field)
                {
                    case 1: ReadPackedOrVarintInts(data, ref pos, end, wireType, proto.ggsp); break;
                    case 2:
                        if (wireType == 0) proto.ggsq = unchecked((int)ReadVarint(data, ref pos, end));
                        else SkipField(data, ref pos, end, wireType);
                        break;
                    case 3:
                        if (wireType == 0) proto.ggst = unchecked((int)ReadVarint(data, ref pos, end));
                        else SkipField(data, ref pos, end, wireType);
                        break;
                    case 5: ReadPackedOrVarintInts(data, ref pos, end, wireType, proto.ggss); break;
                    case 6: ReadPackedOrVarintInts(data, ref pos, end, wireType, proto.ggsn); break;
                    case 7:
                        if (wireType == 2)
                        {
                            int len = checked((int)ReadVarint(data, ref pos, end));
                            int limit = pos + len;
                            if (len < 0 || limit > end) throw new FormatException("Truncated sub-entity");
                            proto.ggsr.Add(DecodeSubEntity(data, pos, limit));
                            pos = limit;
                        }
                        else SkipField(data, ref pos, end, wireType);
                        break;
                    default:
                        SkipField(data, ref pos, end, wireType);
                        break;
                }
            }
            return proto;
        }

        private static Il2CppCore.Rendering.Look.EntityLook LookOf(string base64)
        {
            byte[] bytes = Convert.FromBase64String(base64);
            var proto = DecodeWriteLookToLrq(bytes, 0, bytes.Length);
            if (proto.ggst == 0 && proto.ggsn.Count == 0)
            {
                try { proto = Il2Cpp.lrq.ggsk.ParseFrom(bytes); } catch { }
            }
            return Il2Cpp.ys.rxd(proto) ?? throw new InvalidOperationException("ys.rxd gave nothing");
        }

        /// <summary>
        /// A character drawn alive by the 3.8.2.5 client's AnimatedDisplayerComponent, seated or
        /// in his class's rest; kept from one drawing of the window to the next, made again only
        /// when his look or pose changes. Null falls back to the server's PNG drawing.
        /// </summary>
        private static VisualElement LivePortrait(string place, long id, string look, bool seated)
        {
            if (_liveBroken || string.IsNullOrEmpty(look)) return null;
            string where = place + ":" + id, key = look + (seated ? "|seated" : "|standing");
            if (_live.TryGetValue(where, out var known))
            {
                if (known.Key == key && known.View != null)
                {
                    known.View.RemoveFromHierarchy();
                    return known.View;
                }
                Release(known.View);
                _live.Remove(where);
            }
            Il2CppCore.Rendering.Look.EntityLook entityLook;
            string animationName;
            try
            {
                entityLook = LookOf(look);
                animationName = seated ? Seated : (Il2Cpp.moh.dcpv(entityLook, false) ?? "AnimStatique");
            }
            catch (Exception ex)
            {
                _liveBroken = true;
                MelonLogger.Warning($"[Heroes Reforged] A look could not be read for the client's portraits, the drawn ones stay: {ex}");
                return null;
            }
            try
            {
                var displayer = new Il2CppCore.UILogic.EntityDisplay.AnimatedDisplayerComponent();
                displayer.name = "JondoHeroesReforgedLivePortrait";
                displayer.pickingMode = PickingMode.Ignore;
                displayer.style.flexGrow = new StyleFloat(1f);
                if (seated)
                {
                    displayer.style.flexGrow = new StyleFloat(0f);
                    displayer.style.width = new StyleLength(new Length(Tune("seatedBox", 70f), LengthUnit.Percent));
                    displayer.style.height = new StyleLength(new Length(Tune("seatedBox", 70f), LengthUnit.Percent));
                    displayer.style.alignSelf = new StyleEnum<Align>(Align.Center);
                    displayer.style.marginTop = new StyleLength(StyleKeyword.Auto);
                }
                displayer.Init();
                displayer.autosize = true;
                displayer.RegisterCallback<AttachToPanelEvent>(DelegateSupport.ConvertDelegate<EventCallback<AttachToPanelEvent>>(
                    new Action<AttachToPanelEvent>(_ => Revive(displayer))), TrickleDown.NoTrickleDown);
                displayer.RegisterCallback<GeometryChangedEvent>(DelegateSupport.ConvertDelegate<EventCallback<GeometryChangedEvent>>(
                    new Action<GeometryChangedEvent>(e =>
                    {
                        if (Math.Abs(e.oldRect.width - e.newRect.width) < 1f && Math.Abs(e.oldRect.height - e.newRect.height) < 1f) return;
                        try { displayer.ForceRefresh(); } catch { }
                    })), TrickleDown.NoTrickleDown);
                var animation = new Il2Cpp.mow(
                    animationName,
                    (Il2CppHelpers.Direction)1,
                    true,
                    false,
                    true,
                    false,
                    default(Il2Cpp.mov),
                    default(Il2CppCore.Rendering.Entity.Animations.AnimationPlaybackModeValue),
                    false,
                    new Il2CppSystem.Nullable<float>(),
                    null,
                    false);
                displayer.SetUp(entityLook, animation, false, true, false, false);
                _live[where] = (key, displayer);
                Told($"AnimatedDisplayerComponent {id} {animationName} ({(seated ? "seated" : "standing")})");
                return displayer;
            }
            catch (Exception ex)
            {
                _liveBroken = true;
                MelonLogger.Warning($"[Heroes Reforged] The client's displayer refused, the drawn portraits stay: {ex}");
                return null;
            }
        }

        private static void Revive(Il2CppCore.UILogic.EntityDisplay.AnimatedDisplayerComponent displayer)
        {
            try
            {
                displayer.SetPause(false);
                displayer.ForceReRender();
            }
            catch (Exception ex)
            {
                if (_toldRevive) return;
                _toldRevive = true;
                MelonLogger.Warning($"[Heroes Reforged] A displayer could not be given its turn again: {ex.Message}");
            }
        }

        private static bool HasCharacter(VisualElement view)
        {
            try
            {
                var displayer = view.TryCast<Il2CppCore.UILogic.EntityDisplay.AnimatedDisplayerComponent>();
                if (displayer != null) return displayer.character != null;
                var portrait = view.TryCast<Il2CppCore.UILogic.Components.Figma.EntityPortrait>();
                return portrait != null && portrait.hasCharacter;
            }
            catch { return false; }
        }

        private static void WatchLive()
        {
            if (_live.Count > 0 && !_toldAlive && ++_liveWaits == 10)
            {
                var first = _live.Values.First().View;
                var displayer = first?.TryCast<Il2CppCore.UILogic.EntityDisplay.AnimatedDisplayerComponent>();
                MelonLogger.Msg($"[Heroes Reforged] {_live.Count} live portrait(s), none with a character after 10 s: " +
                                $"{first?.GetIl2CppType().Name}, attached {(first?.panel != null ? "yes" : "no")}, " +
                                $"size {first?.resolvedStyle.width}x{first?.resolvedStyle.height}" +
                                (displayer != null ? $", character {(displayer.character != null ? "yes" : "no")}, texture {(displayer.m_renderTexture != null ? "yes" : "no")}" : ""));
            }
            foreach (var made in _live.Values)
            {
                var view = made.View;
                var under = view?.hierarchy.parent;
                if (under == null || !HasCharacter(view)) continue;
                under.style.backgroundImage = new StyleBackground(StyleKeyword.None);
                var frame = under.hierarchy.parent;
                if (frame != null) frame.style.opacity = new StyleFloat(1f);
                if (_toldAlive) continue;
                _toldAlive = true;
                MelonLogger.Msg($"[Heroes Reforged] A live portrait has its character: {view.GetIl2CppType().Name}.");
            }
        }

        private static void Told(string what)
        {
            if (_toldLive) return;
            _toldLive = true;
            MelonLogger.Msg($"[Heroes Reforged] A live portrait made: {what}.");
        }

        private static void Release(VisualElement view)
        {
            try
            {
                view?.TryCast<Il2CppCore.UILogic.EntityDisplay.AnimatedDisplayerComponent>()?.Release();
                view?.TryCast<Il2CppCore.UILogic.Components.Figma.EntityPortrait>()?.Release();
                view?.RemoveFromHierarchy();
            }
            catch { }
        }

        // ─── Tuning without a restart ────────────────────────────────────────────────────

        private static readonly Dictionary<string, float> _tuning = new Dictionary<string, float>();
        private static DateTime _tuningRead;

        private static string TuningFile => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "HeroesReforgedTuning.cfg");

        /// <summary>
        /// A number the mod draws with, out of UserData\HeroesTuning.cfg («name = value» a line)
        /// when it is there, else its default: read again whenever the file changes, so a size is
        /// set right with the game running. Code itself is only changed by a restart.
        /// </summary>
        private static float Tune(string name, float byDefault)
            => _tuning.TryGetValue(name, out float value) ? value : byDefault;

        /// <summary>Every scan: the file read again when it changed, and what is on screen drawn again with it.</summary>
        private static void ReadTuning()
        {
            string file = TuningFile;
            if (!System.IO.File.Exists(file)) return;
            var written = System.IO.File.GetLastWriteTimeUtc(file);
            if (written == _tuningRead) return;
            _tuningRead = written;
            _tuning.Clear();
            foreach (string line in System.IO.File.ReadAllLines(file))
            {
                string[] parts = line.Split('=');
                if (parts.Length == 2 && float.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                    _tuning[parts[0].Trim()] = value;
            }
            MelonLogger.Msg($"[Heroes Reforged] Tuning read: {string.Join(", ", _tuning.Select(t => t.Key + " = " + t.Value.ToString(CultureInfo.InvariantCulture)))}");
            if (_scroll != null) _scroll.mouseWheelScrollSize = Tune("scrollStep", 48f);
            _windowKey = null;
            _panelKey = null;
            _nextPoll = 0f;
        }

        private static VisualElement Place()
        {
            var place = new VisualElement();
            place.style.flexGrow = new StyleFloat(1f);
            place.style.flexBasis = new StyleLength(0f);
            place.style.minWidth = new StyleLength(0f);
            place.style.marginLeft = new StyleLength(6f);
            place.style.marginRight = new StyleLength(6f);
            place.style.marginTop = new StyleLength(6f);
            place.style.marginBottom = new StyleLength(6f);
            return place;
        }

        /// <summary>An empty place in the 2x4 card grid.</summary>
        private static VisualElement Empty()
        {
            var place = Place();
            place.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.13f, 0.14f, 0.22f, 0.55f));
            Round(place, 3f);
            return place;
        }

        /// <summary>An invisible placeholder preserving 4-column card widths on the last row past eight.</summary>
        private static VisualElement Spacer()
        {
            var place = Place();
            place.pickingMode = PickingMode.Ignore;
            return place;
        }

        private static VisualElement Card(JsonElement who, bool roomLeft, bool masterFighting)
        {
            long id = Long(who, "id");
            bool master = Bool(who, "master"), hero = Bool(who, "hero"), busy = Bool(who, "busy");
            bool connected = master || hero;

            var card = Place();
            card.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.11f, 0.11f, 0.17f, 0.95f));
            card.style.borderTopWidth = card.style.borderBottomWidth = card.style.borderLeftWidth = card.style.borderRightWidth = new StyleFloat(2f);
            var edge = master ? new UnityEngine.Color(0.85f, 0.70f, 0.30f, 1f)
                     : hero ? new UnityEngine.Color(0.40f, 0.40f, 0.52f, 1f)
                     : new UnityEngine.Color(0.22f, 0.22f, 0.30f, 1f);
            card.style.borderTopColor = card.style.borderBottomColor = card.style.borderLeftColor = card.style.borderRightColor = new StyleColor(edge);
            Round(card, 3f);

            // The head: the name and the level, a crown for the master, a light for the connected.
            var head = new VisualElement();
            head.style.height = new StyleLength(50f);
            head.style.justifyContent = new StyleEnum<Justify>(Justify.Center);
            head.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.24f, 0.24f, 0.32f, 1f));
            var name = Label(Str(who, "name"), 15f, true);
            name.style.unityTextAlign = new StyleEnum<UnityEngine.TextAnchor>(UnityEngine.TextAnchor.MiddleCenter);
            name.style.marginBottom = new StyleLength(0f);
            if (master) name.style.color = new StyleColor(Gold);
            head.Add(name);
            var level = Label(T("level", Int(who, "level")), 12f);
            level.style.unityTextAlign = new StyleEnum<UnityEngine.TextAnchor>(UnityEngine.TextAnchor.MiddleCenter);
            level.style.color = new StyleColor(new UnityEngine.Color(0.70f, 0.70f, 0.78f, 1f));
            level.style.marginBottom = new StyleLength(0f);
            head.Add(level);
            if (master) head.Add(Crown());
            head.Add(Light(connected));
            card.Add(head);

            // The portrait, on its glow.
            var frame = new VisualElement();
            frame.style.flexGrow = new StyleFloat(1f);
            frame.style.marginLeft = frame.style.marginRight = frame.style.marginTop = new StyleLength(8f);
            frame.style.backgroundImage = new StyleBackground(Glow());
            frame.style.backgroundSize = new StyleBackgroundSize(new BackgroundSize(BackgroundSizeType.Cover));
            var picture = new VisualElement();
            picture.style.flexGrow = new StyleFloat(1f);
            picture.style.marginTop = picture.style.marginBottom = new StyleLength(10f);
            // The client's own portrait, alive: seated when he is not in the world, standing when
            // he is. The server's still drawing when the client's cannot be had.
            // The drawn portrait under it until the live one has its character (WatchLive).
            var live = LivePortrait("card", id, Str(who, "look"), seated: !connected);
            bool alive = live != null && HasCharacter(live);
            if (_portraits.TryGetValue(id, out var portrait))
            {
                if (!alive) picture.style.backgroundImage = new StyleBackground(portrait);
                picture.style.backgroundSize = new StyleBackgroundSize(new BackgroundSize(BackgroundSizeType.Contain));
            }
            else AskPortrait(id);
            if (live != null) picture.Add(live);
            frame.Add(picture);
            if (!connected && !alive) frame.style.opacity = new StyleFloat(0.45f);
            card.Add(frame);

            // What can be done with him.
            var foot = new VisualElement();
            foot.style.height = new StyleLength(44f);
            foot.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
            foot.style.alignItems = new StyleEnum<Align>(Align.Center);
            foot.style.justifyContent = new StyleEnum<Justify>(Justify.Center);
            // A hero's bag, sheet and spells, to look at.
            if (hero)
            {
                string heroName = Str(who, "name");
                for (int view = 0; view < 3; view++)
                {
                    int which = view;
                    var icon = Toggle(Do(() => OpenSheet(id, heroName, which)), Glyph(3 + which), false);
                    icon.style.width = new StyleLength(28f);
                    icon.style.marginRight = new StyleLength(4f);
                    foot.Add(Hint(icon, which == 0 ? "hint.bag" : which == 1 ? "hint.stats" : "hint.spells"));
                }
            }
            if (master) foot.Add(Note(T("master")));
            else if (Bool(who, "inFight")) foot.Add(Note(T("fighting")));
            else if (hero) foot.Add(Button(Do(() => Act("heroes/disconnect", id)), T("disconnect"), false, !masterFighting));
            else if (busy) foot.Add(Note(T("busy")));
            else foot.Add(Button(Do(() => Act("heroes/connect", id)), T("connect"), true, roomLeft && !masterFighting));
            card.Add(foot);
            return card;
        }

        // ─── The menus' button ───────────────────────────────────────────────────────────

        private static UnityEngine.Texture2D _icon;
        private static string _toldMenu;

        /// <summary>
        /// A Heroes button in the MENUS window's grid (BannerMenuBinding's gd_btnUis), in the free
        /// place after its last button, the size of the others; placed again every scan, as the
        /// window is drawn again or resized, and put away when no place is free.
        /// </summary>
        /// <remarks>
        /// Laid over the grid, not into one of its rows: the grid is a scroll view as wide as its
        /// rows, and a button put after a row's last slot was there all along, clipped out of sight.
        /// </remarks>
        private static void PutMenuButton()
        {
            // The documents fetched again every few seconds, or once one of them is gone: looking
            // them all up is the dearest part of a scan that finds nothing to do.
            float clock = UnityEngine.Time.unscaledTime;
            if (_menuDocuments == null || clock >= _menuDocumentsUntil || _menuDocuments.Any(d => d == null))
            {
                _menuDocuments = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIDocument>());
                _menuDocumentsUntil = clock + 5f;
            }
            var documents = _menuDocuments;

            // The window's grid looked up first by name, inside the game (a managed wrapper for the
            // one element found, not for every element of every document): the whole walk below
            // took 5 ms and 0.7 MB every second, menus shut, a stutter while walking about.
            VisualElement named = _menuNamed != null && _menuNamed.panel != null ? _menuNamed : null;
            for (int i = 0; i < documents.Length && named == null; i++)
            {
                var root = documents[i]?.TryCast<UIDocument>()?.rootVisualElement;
                if (root != null) named = UQueryExtensions.Q(root, "gd_btnUis", (string)null);
            }
            _menuNamed = named;
            if (named == null || named.panel == null || named.resolvedStyle.display == DisplayStyle.None
                || named.resolvedStyle.visibility != Visibility.Visible || named.worldBound.width <= 4f) return;

            VisualElement host = null, model = null, other = null;
            (float, float, UnityEngine.Vector2) place = default;

            // Room left in the window's own grid -- the usual case --: the button goes there, and
            // the walk for the grids holding what the «+» folds away is not needed.
            var direct = FreePlace(named, out var directModel, out var directOther);
            if (direct != null)
            {
                host = named; model = directModel; other = directOther; place = direct.Value;
            }
            else
            {
                // The whole walk only when the layers changed since the last one -- a window or
                // the "+" button's list opened --: with the grid full and nothing new, its answer stands.
                int layers = LayersSignature(documents);
                if (layers == _layersWalked && _menuGrids != null && _menuGrids.All(g => g.panel != null))
                {
                    foreach (var grid in _menuGrids)
                    {
                        if (grid.Pointer == named.Pointer) continue;
                        var found = FreePlace(grid, out var m, out var o);
                        if (found == null) continue;
                        host = grid; model = m; other = o; place = found.Value;
                        break;
                    }
                    goto placed;
                }
                _layersWalked = layers;
                _menuGrids = null;
                var grids = new List<VisualElement>();
                for (int i = 0; i < documents.Length; i++)
                {
                    var root = documents[i]?.TryCast<UIDocument>()?.rootVisualElement;
                    if (root != null) GridsUnder(root, grids);
                }
                grids = grids.Where(g => g.panel != null && g.resolvedStyle.display != DisplayStyle.None
                                         && g.resolvedStyle.visibility == Visibility.Visible && g.worldBound.width > 4f).ToList();
                var main = grids.FirstOrDefault(g => g.name == "gd_btnUis");
                if (main == null) return;

                // The menu's own grids: its grid of buttons first, then whatever holds the buttons it
                // has no room for -- the «+»'s, the list it pops up --, as the game puts its own there.
                var candidates = new List<VisualElement> { main };
                candidates.AddRange(grids.Where(g => g != main && OfTheMenu(g)));
                _menuGrids = candidates;
                string key = string.Join(" | ", grids.Select(g => $"{g.name}{(candidates.Contains(g) ? "*" : "")}"));
                if (key != _toldGrids)
                {
                    _toldGrids = key;
                    MelonLogger.Msg($"[Heroes Reforged] Slot grids shown: {key}");
                }

                foreach (var grid in candidates)
                {
                    var found = FreePlace(grid, out var m, out var o);
                    if (found == null) continue;
                    host = grid; model = m; other = o; place = found.Value;
                    break;
                }
            }

            placed:
            // No free slot in sight: hidden, as the game's own buttons folded behind its «+» are.
            if (host == null)
            {
                if (_menuButton != null) _menuButton.style.display = new StyleEnum<DisplayStyle>(DisplayStyle.None);
                return;
            }

            if (_menuButton == null || _menuButton.panel == null) _menuButton = MenuButton(host);
            else if (_menuButton.hierarchy.parent != host)
            {
                host.hierarchy.Add(_menuButton);
                _dressedFor = default;
            }
            var (x, y, slot) = place;
            _menuButton.style.display = new StyleEnum<DisplayStyle>(DisplayStyle.Flex);
            _menuButton.style.left = new StyleLength(x);
            _menuButton.style.top = new StyleLength(y);
            _menuButton.style.width = new StyleLength(slot.x);
            _menuButton.style.height = new StyleLength(slot.y);
            if (_dressedFor != slot)
            {
                _dressedFor = slot;
                Dress(_menuButton, model, other, slot);
            }
        }

        private static VisualElement _menuButton;
        private static string _toldGrids;

        /// <summary>The menu's grids the last walk found, and the layers it was made over.</summary>
        private static List<VisualElement> _menuGrids;
        private static VisualElement _menuNamed;
        private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<UnityEngine.Object> _menuDocuments;
        private static float _menuDocumentsUntil;
        private static int _layersWalked = int.MinValue;

        /// <summary>
        /// A cheap mark of the documents' layers -- how many children each root and each of its
        /// layers holds, and whether the "+" button's grid is up --: it changes as a window or a list opens.
        /// </summary>
        private static int LayersSignature(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<UnityEngine.Object> documents)
        {
            int mark = documents.Length;
            for (int i = 0; i < documents.Length; i++)
            {
                var root = documents[i]?.TryCast<UIDocument>()?.rootVisualElement;
                if (root == null) continue;
                int kids = Kids(root);
                mark = mark * 31 + kids;
                for (int j = 0; j < kids; j++) mark = mark * 31 + Kids(Kid(root, j));
                var more = UQueryExtensions.Q(root, "gd_additionalBtns", (string)null);
                mark = mark * 31 + (more == null ? 0 : more.resolvedStyle.display == DisplayStyle.None ? 1 : 2);
            }
            return mark;
        }

        /// <summary>Every slot grid of the client's under an element.</summary>
        private static void GridsUnder(VisualElement element, List<VisualElement> into)
        {
            for (int i = 0; i < Kids(element); i++)
            {
                var child = Kid(element, i);
                if (child.TryCast<Il2CppCore.UILogic.Components.Slots.SlotGrid>() != null) into.Add(child);
                else GridsUnder(child, into);
            }
        }

        /// <summary>
        /// Whether a grid belongs to the MENUS window: under it, or named as its buttons' grids are
        /// (gd_btnUis, gd_additionalBtns), or under something named for the banner -- the list the
        /// «+» pops up may stand on a layer of its own.
        /// </summary>
        private static bool OfTheMenu(VisualElement grid)
        {
            if (grid.name != null && grid.name.IndexOf("btn", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            for (var up = grid.hierarchy.parent; up != null; up = up.hierarchy.parent)
                if (up.name != null && (up.name.IndexOf("Banner", StringComparison.OrdinalIgnoreCase) >= 0
                                        || up.name.IndexOf("moreBtn", StringComparison.OrdinalIgnoreCase) >= 0
                                        || up.name.IndexOf("additional", StringComparison.OrdinalIgnoreCase) >= 0))
                    return true;
            return false;
        }

        /// <summary>The slot size the grid's button was last dressed for.</summary>
        private static UnityEngine.Vector2 _dressedFor;

        /// <summary>
        /// The game's own look laid into the button, layer by layer off one of its slots: what two
        /// slots both show -- the frame, its border, its back -- is copied, and the picture they
        /// differ in, which is each one's icon, is ours (<see cref="Figure"/>).
        /// </summary>
        private static void Dress(VisualElement button, VisualElement model, VisualElement other, UnityEngine.Vector2 size)
        {
            button.Clear();
            bool icon = false;
            if (model != null) Layers(model, other, model.worldBound, button, ref icon);
            if (!icon)
            {
                var picture = Layer(size.x * 0.14f, size.y * 0.14f, size.x * 0.72f, size.y * 0.72f);
                picture.style.backgroundImage = new StyleBackground(Figure());
                picture.style.backgroundSize = new StyleBackgroundSize(new BackgroundSize(BackgroundSizeType.Contain));
                button.Add(picture);
            }

            // The light the pointer turns on: the frame's shape, a little paler.
            float radius = 0f;
            for (int i = 0; i < button.childCount && radius <= 0f; i++)
                radius = button[i].style.borderTopLeftRadius.value.value;
            var light = Layer(0f, 0f, size.x, size.y);
            light.name = "JondoHeroesReforgedLight";
            light.style.backgroundColor = new StyleColor(new UnityEngine.Color(1f, 1f, 1f, 0.16f));
            light.style.borderTopLeftRadius = light.style.borderTopRightRadius =
                light.style.borderBottomLeftRadius = light.style.borderBottomRightRadius = new StyleLength(radius > 0f ? radius : 4f);
            light.style.display = new StyleEnum<DisplayStyle>(DisplayStyle.None);
            button.Add(light);
        }

        /// <summary>The button lit or not, as the pointer is on it or not.</summary>
        private static void Lit(VisualElement button, bool on)
        {
            try
            {
                var light = new List<VisualElement>();
                Named(button, "JondoHeroesReforgedLight", light);
                foreach (var one in light) one.style.display = new StyleEnum<DisplayStyle>(on ? DisplayStyle.Flex : DisplayStyle.None);
            }
            catch { }
        }

        private static void Layers(VisualElement a, VisualElement b, UnityEngine.Rect origin, VisualElement into, ref bool icon)
        {
            var s = a.resolvedStyle;
            if (s.display == DisplayStyle.None || s.visibility != Visibility.Visible || s.opacity < 0.02f) return;
            // Its words -- a shortcut's letter, a count -- are its own, not the frame's.
            if (a.TryCast<TextElement>() != null) return;
            var r = a.worldBound;
            if (r.width >= 1f && r.height >= 1f)
            {
                var layer = Layer(r.x - origin.x, r.y - origin.y, r.width, r.height);
                layer.style.backgroundColor = new StyleColor(s.backgroundColor);
                layer.style.borderTopWidth = new StyleFloat(s.borderTopWidth);
                layer.style.borderBottomWidth = new StyleFloat(s.borderBottomWidth);
                layer.style.borderLeftWidth = new StyleFloat(s.borderLeftWidth);
                layer.style.borderRightWidth = new StyleFloat(s.borderRightWidth);
                layer.style.borderTopColor = new StyleColor(s.borderTopColor);
                layer.style.borderBottomColor = new StyleColor(s.borderBottomColor);
                layer.style.borderLeftColor = new StyleColor(s.borderLeftColor);
                layer.style.borderRightColor = new StyleColor(s.borderRightColor);
                layer.style.borderTopLeftRadius = new StyleLength(s.borderTopLeftRadius);
                layer.style.borderTopRightRadius = new StyleLength(s.borderTopRightRadius);
                layer.style.borderBottomLeftRadius = new StyleLength(s.borderBottomLeftRadius);
                layer.style.borderBottomRightRadius = new StyleLength(s.borderBottomRightRadius);
                layer.style.opacity = new StyleFloat(s.opacity);
                var picture = s.backgroundImage;
                if (HasPicture(picture))
                {
                    if (b != null && SamePicture(picture, b.resolvedStyle.backgroundImage))
                    {
                        layer.style.backgroundImage = new StyleBackground(picture);
                        layer.style.unityBackgroundImageTintColor = new StyleColor(s.unityBackgroundImageTintColor);
                        try { layer.style.backgroundSize = new StyleBackgroundSize(s.backgroundSize); } catch { }
                        try { layer.style.unitySliceLeft = new StyleInt(s.unitySliceLeft); layer.style.unitySliceRight = new StyleInt(s.unitySliceRight);
                              layer.style.unitySliceTop = new StyleInt(s.unitySliceTop); layer.style.unitySliceBottom = new StyleInt(s.unitySliceBottom); } catch { }
                    }
                    else if (!icon)
                    {
                        icon = true;
                        layer.style.backgroundImage = new StyleBackground(Figure());
                        layer.style.backgroundSize = new StyleBackgroundSize(new BackgroundSize(BackgroundSizeType.Contain));
                    }
                }
                into.Add(layer);
            }
            for (int i = 0; i < Kids(a); i++)
                Layers(Kid(a, i), b != null && i < Kids(b) ? Kid(b, i) : null, origin, into, ref icon);
        }

        private static VisualElement Layer(float left, float top, float width, float height)
        {
            var layer = new VisualElement();
            layer.pickingMode = PickingMode.Ignore;
            layer.style.position = new StyleEnum<Position>(Position.Absolute);
            layer.style.left = new StyleLength(left);
            layer.style.top = new StyleLength(top);
            layer.style.width = new StyleLength(width);
            layer.style.height = new StyleLength(height);
            return layer;
        }

        private static bool HasPicture(Background picture)
            => picture.texture != null || picture.sprite != null || picture.vectorImage != null || picture.renderTexture != null;

        private static bool SamePicture(Background a, Background b)
        {
            static IntPtr At(UnityEngine.Object o) => o == null ? IntPtr.Zero : o.Pointer;
            return At(a.texture) == At(b.texture) && At(a.sprite) == At(b.sprite)
                   && At(a.vectorImage) == At(b.vectorImage) && At(a.renderTexture) == At(b.renderTexture);
        }

        /// <summary>
        /// Opens or closes the window at the press, before the grid's own handling -- a slot's
        /// drag -- swallows the click a Clickable waits for.
        /// </summary>
        private static void Pressed(VisualElement button)
            => button.RegisterCallback<PointerDownEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerDownEvent>>(
                new Action<PointerDownEvent>(e =>
                {
                    try { e.StopImmediatePropagation(); } catch { }
                    if (_window != null) Close(); else Open();
                })), TrickleDown.TrickleDown);

        /// <summary>
        /// The grid's first empty slot after its last button -- left, top and size, the grid's own
        /// --, or null when there is none, or when it is in a row out of sight. The grid fills its
        /// last row with empty slots; a button's slot shows more than an empty one does.
        /// </summary>
        /// <remarks>
        /// The window made narrow, the grid shows its first rows and a «+» that unfolds the rest
        /// upwards: an empty slot in a row folded away is out of the scroll view's sight, and the
        /// button with it, as the game's own buttons in that row are.
        /// </remarks>
        private static (float, float, UnityEngine.Vector2)? FreePlace(VisualElement grid, out VisualElement model, out VisualElement other)
        {
            model = other = null;
            var slots = new List<VisualElement>();
            SlotsUnder(grid, slots);
            slots = slots.Where(s => s.resolvedStyle.display != DisplayStyle.None && s.resolvedStyle.visibility == Visibility.Visible
                                     && s.worldBound.width > 4f)
                         .OrderBy(s => Math.Round(s.worldBound.y)).ThenBy(s => s.worldBound.x).ToList();
            if (slots.Count < 2) return null;
            var weight = slots.ToDictionary(s => s, Shows);
            var sorted = weight.Values.OrderBy(v => v).ToList();
            int usual = sorted[sorted.Count / 2];
            var full = slots.Where(s => weight[s] >= usual).ToList();
            if (full.Count < 2) return null;
            var modOverlays = new List<UnityEngine.Rect>();
            for (int i = 0; i < Kids(grid); i++)
            {
                var child = Kid(grid, i);
                if (child.name == MenuButtonName) continue;
                if (child.TryCast<Il2CppCore.UILogic.Components.Slots.Slot>() != null) continue;
                if (child.resolvedStyle.display == DisplayStyle.None || child.resolvedStyle.visibility != Visibility.Visible) continue;
                if (child.resolvedStyle.position == Position.Absolute && child.worldBound.width > 4f)
                    modOverlays.Add(child.worldBound);
            }

            int lastFull = slots.IndexOf(full[^1]);
            VisualElement free = null;
            for (int i = lastFull + 1; i < slots.Count; i++)
            {
                var candidate = slots[i];
                if (weight[candidate] >= usual) continue;
                var center = candidate.worldBound.center;
                if (modOverlays.Any(rect => rect.Contains(center))) continue;
                free = candidate;
                break;
            }

            var viewports = new List<VisualElement>();
            Named(grid, "unity-content-viewport", viewports);
            var sight = viewports.Count > 0 ? viewports[0].worldBound : grid.worldBound;
            bool seen = free != null && sight.Contains(free.worldBound.center);
            string told = $"{grid.name}: {slots.Count} slot(s), {full.Count} showing a button, " +
                          $"{(free == null ? "none free" : seen ? "one free in sight" : "one free out of sight")}";
            if (told != _toldMenu)
            {
                _toldMenu = told;
                MelonLogger.Msg($"[Heroes Reforged] MENUS {told}; weights {string.Join(",", sorted)}.");
            }
            if (!seen) return null;

            // The look is copied off two plain slots -- no warning dot on them, which shows more.
            var plain = full.Where(s => weight[s] == usual).Take(2).ToList();
            model = plain.Count > 0 ? plain[0] : full[0];
            other = plain.Count > 1 ? plain[1] : full[1];

            var at = free.worldBound;
            var origin = grid.worldBound;
            return (at.x - origin.x, at.y - origin.y, new UnityEngine.Vector2(at.width, at.height));
        }

        /// <summary>Every slot of the client's under an element, ours left out.</summary>
        private static void SlotsUnder(VisualElement element, List<VisualElement> into)
        {
            for (int i = 0; i < Kids(element); i++)
            {
                var child = Kid(element, i);
                if (child.name == MenuButtonName || child.name == "JondoHeroesMenuButton" || child.name == "JondoIACombatMenuButton" || child.name == "JondoDofusQoLMenuButton" || child.name == "JondoAutoFarmMenuButton") continue;
                if (child.TryCast<Il2CppCore.UILogic.Components.Slots.Slot>() != null) into.Add(child);
                else SlotsUnder(child, into);
            }
        }

        /// <summary>How much a slot shows: the elements in it that are shown, and the pictures among them.</summary>
        private static int Shows(VisualElement element)
        {
            if (element.resolvedStyle.display == DisplayStyle.None || element.resolvedStyle.visibility != Visibility.Visible) return 0;
            int count = 1;
            try
            {
                var picture = element.resolvedStyle.backgroundImage;
                if (picture.texture != null || picture.sprite != null || picture.vectorImage != null || picture.renderTexture != null) count++;
            }
            catch { }
            for (int i = 0; i < Kids(element); i++) count += Shows(Kid(element, i));
            return count;
        }

        /// <summary>The button itself, laid over the grid: its place is set by <see cref="PutMenuButton"/>.</summary>
        private const string MenuButtonName = "JondoHeroesReforgedMenuButton";

        private static VisualElement MenuButton(VisualElement grid)
        {
            try
            {
                for (int i = grid.hierarchy.childCount - 1; i >= 0; i--)
                {
                    var existing = grid.hierarchy.ElementAt(i);
                    if (existing != null && string.Equals(existing.name, MenuButtonName, StringComparison.Ordinal))
                        existing.RemoveFromHierarchy();
                }
            }
            catch { }
            var button = new VisualElement();
            button.name = MenuButtonName;
            button.style.position = new StyleEnum<Position>(Position.Absolute);
            // Dressed once placed, at the size it takes (Dress).
            _dressedFor = default;
            Pressed(button);
            Hint(button, "hint.window");
            // Lit under the pointer, as the game's own buttons are (the light laid by Dress).
            button.RegisterCallback<PointerEnterEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerEnterEvent>>(
                new Action<PointerEnterEvent>(_ => Lit(button, true))), TrickleDown.NoTrickleDown);
            button.RegisterCallback<PointerLeaveEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerLeaveEvent>>(
                new Action<PointerLeaveEvent>(_ => Lit(button, false))), TrickleDown.NoTrickleDown);
            grid.hierarchy.Add(button);
            return button;
        }

        /// <summary>Every element under <paramref name="element"/> with that name, the deepest first.</summary>
        private static void Named(VisualElement element, string name, List<VisualElement> into)
        {
            for (int i = 0; i < Kids(element); i++) Named(Kid(element, i), name, into);
            if (element.name == name) into.Add(element);
        }

        // An element's own children, its hierarchy's: a virtual grid's rows are there, and not
        // under its content container, which is what childCount and [i] read.
        private static int Kids(VisualElement element) => element.hierarchy.childCount;
        private static VisualElement Kid(VisualElement element, int i) => element.hierarchy.ElementAt(i);

        private static void Describe(VisualElement element, int depth, System.Text.StringBuilder into)
        {
            if (depth > 6 || into.Length > 6000) return;
            into.Append(new string(' ', depth * 2)).Append(element.GetIl2CppType().Name).Append(" «").Append(element.name)
                .Append("» ").Append(Kids(element)).Append(" child(ren) ")
                .Append(element.resolvedStyle.width).Append('x').Append(element.resolvedStyle.height).Append('\n');
            for (int i = 0; i < Kids(element) && i < 4; i++) Describe(Kid(element, i), depth + 1, into);
        }

        private static UnityEngine.Texture2D _figure;

        /// <summary>
        /// The MENUS button's picture: the two heroes and the crown alone, coloured as the game's
        /// own pictures are, for the frame copied off its slots (<see cref="Dress"/>).
        /// </summary>
        private static UnityEngine.Texture2D Figure() => _figure ??= Draw(framed: false);

        /// <summary>
        /// The button's icon, drawn here: a gold square like the bar's others, two heroes' busts
        /// side by side and a crown on the one in front. Three by three samples a pixel.
        /// </summary>
        private static UnityEngine.Texture2D Icon() => _icon ??= Draw(framed: true);

        private static UnityEngine.Texture2D Draw(bool framed)
        {
            const int size = 64;
            var outline = new UnityEngine.Color(0.36f, 0.17f, 0.04f, 1f);
            var texture = new UnityEngine.Texture2D(size, size, UnityEngine.TextureFormat.RGBA32, false);
            for (int py = 0; py < size; py++)
                for (int px = 0; px < size; px++)
                {
                    float r = 0, g = 0, b = 0, a = 0;
                    for (int sy = 0; sy < 3; sy++)
                        for (int sx = 0; sx < 3; sx++)
                        {
                            float x = px + (sx + 0.5f) / 3f, y = py + (sy + 0.5f) / 3f;
                            var c = framed ? IconAt(x, y, outline) : FigureAt(x, y);
                            r += c.r * c.a; g += c.g * c.a; b += c.b * c.a; a += c.a;
                        }
                    var color = a > 0 ? new UnityEngine.Color(r / a, g / a, b / a, a / 9f) : new UnityEngine.Color(0, 0, 0, 0);
                    texture.SetPixel(px, size - 1 - py, color);
                }
            texture.Apply();
            texture.wrapMode = UnityEngine.TextureWrapMode.Clamp;
            texture.hideFlags = UnityEngine.HideFlags.DontUnloadUnusedAsset;
            return texture;
        }

        /// <summary>
        /// The two heroes with no square round them, y going down: the one behind blue, the one in
        /// front warm, the crown gold, all edged dark as the game's pictures are.
        /// </summary>
        private static UnityEngine.Color FigureAt(float x, float y)
        {
            var outline = new UnityEngine.Color(0.17f, 0.10f, 0.06f, 1f);
            var color = new UnityEngine.Color(0, 0, 0, 0);
            if (y > 58f) return color;
            color = Bust(x, y, 22f, 24f, 8f, color, new UnityEngine.Color(0.55f, 0.78f, 0.98f, 1f), outline);
            color = Bust(x, y, 39f, 29f, 9f, color, new UnityEngine.Color(1f, 0.74f, 0.40f, 1f), outline);
            if (InCrown(x, y, 39f, 14f)) color = new UnityEngine.Color(1f, 0.86f, 0.20f, 1f);
            else if (InCrown(x, y, 39f, 14f, 1.6f)) color = outline;
            // The bottom cut straight and edged, as the shoulders end.
            if (color.a > 0f && y > 55.6f) color = outline;
            return color;
        }

        /// <summary>The icon at a point, y going down: the last shape that holds it wins.</summary>
        private static UnityEngine.Color IconAt(float x, float y, UnityEngine.Color outline)
        {
            var color = new UnityEngine.Color(0, 0, 0, 0);
            // The square, gold at the top and orange at the bottom, with its dark edge.
            float box = RoundBox(x - 32f, y - 32f, 29f, 29f, 11f);
            if (box > 0f) return color;
            color = box > -2.2f ? outline : UnityEngine.Color.Lerp(new UnityEngine.Color(1f, 0.80f, 0.32f, 1f), new UnityEngine.Color(0.90f, 0.42f, 0.08f, 1f), y / 64f);
            // The hero behind, a little paler, and the one in front.
            color = Bust(x, y, 23f, 25f, 7.5f, color, new UnityEngine.Color(0.98f, 0.88f, 0.70f, 1f), outline);
            color = Bust(x, y, 38f, 29f, 8.5f, color, UnityEngine.Color.white, outline);
            // His crown: a band and three points over his head.
            if (InCrown(x, y, 38f, 16f)) color = new UnityEngine.Color(1f, 0.88f, 0.22f, 1f);
            else if (InCrown(x, y, 38f, 16f, 1.4f)) color = outline;
            // Nothing may spill over the square's edge.
            return box > -2.2f ? outline : color;
        }

        private static UnityEngine.Color Bust(float x, float y, float cx, float headY, float headR,
                                              UnityEngine.Color under, UnityEngine.Color fill, UnityEngine.Color outline)
        {
            float head = (float)Math.Sqrt((x - cx) * (x - cx) + (y - headY) * (y - headY)) - headR;
            float rx = headR * 1.75f, ry = headR * 1.30f, sy = headY + headR * 2.55f;
            float dx = (x - cx) / rx, dy = (y - sy) / ry;
            float shoulders = ((float)Math.Sqrt(dx * dx + dy * dy) - 1f) * Math.Min(rx, ry);
            if (y > sy) shoulders = Math.Abs(x - cx) - rx;   // straight down to the square's edge
            float d = Math.Min(head, shoulders);
            if (d < -1.6f) return fill;
            if (d < 0.6f) return outline;
            return under;
        }

        private static bool InCrown(float x, float y, float cx, float top, float grow = 0f)
        {
            float left = cx - 7f - grow, right = cx + 7f + grow, bottom = top + 7f + grow, band = top + 3.5f;
            if (x < left || x > right || y > bottom || y < top - grow) return false;
            if (y >= band) return true;
            // Three points: their tips at the edges and in the middle.
            float t = (x - left) / (right - left);
            float tri = Math.Abs(((t * 2f) % 1f) * 2f - 1f);
            float tipY = top - grow + (1f - tri) * (band - top + grow);
            return y >= tipY;
        }

        private static float RoundBox(float x, float y, float hw, float hh, float r)
        {
            float qx = Math.Abs(x) - hw + r, qy = Math.Abs(y) - hh + r;
            float ox = Math.Max(qx, 0f), oy = Math.Max(qy, 0f);
            return (float)Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0f) - r;
        }

        // ─── The group panel ─────────────────────────────────────────────────────────────

        private static VisualElement _panel;
        private static VisualElement _members;
        private static bool _folded;
        private static string _panelKey;

        /// <summary>
        /// The group at the side of the screen while any hero is connected: each one's portrait and
        /// life, a crown for the master, and for each the automatic pass of his turns (heroes) and
        /// whether the group's items go to him.
        /// </summary>
        private static void RenderPanel()
        {
            var group = new List<JsonElement>();
            long lootTo = 0;
            if (_list is JsonElement list && Bool(list, "on") && list.TryGetProperty("characters", out var all))
            {
                lootTo = Long(list, "lootTo");
                group = all.EnumerateArray().Where(c => Bool(c, "master") || Bool(c, "hero")).ToList();
            }
            SpellBarLines(group.Count >= 2);
            _heroIds.Clear();
            foreach (var member in group)
            {
                if (Bool(member, "hero"))
                    _heroIds.Add(Long(member, "id"));
            }
            if (group.Count < 2)
            {
                if (_panel != null) { try { _panel.RemoveFromHierarchy(); } catch { } _panel = null; }
                _panelKey = null;
                return;
            }
            // Drawn again only when something in it changed: a hint under the pointer stays.
            // Life left out: it changes all along, and is put in the gauges where they stand.
            string key = Shape(_list.Value) + ":" +
                         string.Join(",", group.Select(g => _portraits.ContainsKey(Long(g, "id")) ? 1 : 0));
            if (_panel != null && _panel.panel != null && key == _panelKey)
            {
                foreach (var who in group)
                {
                    if (!_fills.TryGetValue(Long(who, "id"), out var gaugeFill)) continue;
                    int now = Int(who, "life"), top = Int(who, "maxLife");
                    gaugeFill.style.height = new StyleLength(new Length(top > 0 ? Math.Clamp(100f * now / top, 0f, 100f) : 0f, LengthUnit.Percent));
                }
                return;
            }
            _panelKey = key;
            HideHint();
            if (_panel == null || _panel.panel == null)
            {
                var layer = FindLayer();
                if (layer == null) return;
                InstallInputGuard();
                _panel = new VisualElement();
                _panel.name = "JondoHeroesReforgedGroup";
                _panel.style.position = new StyleEnum<Position>(Position.Absolute);
                _panel.style.right = new StyleLength(8f);
                _panel.style.top = new StyleLength(170f);
                _panel.style.width = new StyleLength(112f);
                _panel.style.paddingLeft = _panel.style.paddingRight = _panel.style.paddingBottom = new StyleLength(4f);
                _panel.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.16f, 0.16f, 0.27f, 0.92f));
                _panel.style.borderTopWidth = _panel.style.borderBottomWidth = _panel.style.borderLeftWidth = _panel.style.borderRightWidth = new StyleFloat(1f);
                var line = new UnityEngine.Color(0.40f, 0.40f, 0.55f, 1f);
                _panel.style.borderTopColor = _panel.style.borderBottomColor = _panel.style.borderLeftColor = _panel.style.borderRightColor = new StyleColor(line);
                Round(_panel, 3f);

                var bar = new VisualElement();
                bar.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
                bar.style.justifyContent = new StyleEnum<Justify>(Justify.SpaceBetween);
                bar.style.height = new StyleLength(24f);
                bar.style.alignItems = new StyleEnum<Align>(Align.Center);
                bar.Add(Hint(Tool(Do(() => { _folded = !_folded; if (_members != null) _members.style.display = new StyleEnum<DisplayStyle>(_folded ? DisplayStyle.None : DisplayStyle.Flex); }), "—"), "hint.fold"));
                // The window's own icon, the MENUS button's: the game's font has no «≡».
                var opener = Tool(Do(() => { if (_window != null) Close(); else Open(); }), "");
                opener.style.backgroundImage = new StyleBackground(Icon());
                opener.style.backgroundSize = new StyleBackgroundSize(new BackgroundSize(BackgroundSizeType.Contain));
                opener.style.backgroundColor = new StyleColor(new UnityEngine.Color(0, 0, 0, 0));
                bar.Add(Hint(opener, "hint.window"));
                _panel.Add(bar);
                _members = new VisualElement();
                _members.style.display = new StyleEnum<DisplayStyle>(_folded ? DisplayStyle.None : DisplayStyle.Flex);
                _panel.Add(_members);
                KeepEvents(_panel);
                layer.Add(_panel);
                Draggable(_panel, layer);
                PanelPrefs();
                if (_panelX.Value >= 0f && _panelY.Value >= 0f) PlacePanel(layer, _panelX.Value, _panelY.Value);
            }
            _members.Clear();
            foreach (var who in group) _members.Add(Member(who, lootTo));
        }

        // ─── Moving the group panel ──────────────────────────────────────────────────────

        private static MelonPreferences_Entry<float> _panelX, _panelY;
        private static bool _dragging;
        private static UnityEngine.Vector2 _dragFrom, _panelFrom;
        private static VisualElement _dragLayer;

        /// <summary>Where the player left the panel, kept from one session to the next (UserData\MelonPreferences.cfg).</summary>
        private static void PanelPrefs()
        {
            if (_panelX != null) return;
            var category = MelonPreferences.CreateCategory("HeroesReforged");
            _panelX = category.CreateEntry("PanelX", -1f);
            _panelY = category.CreateEntry("PanelY", -1f);
        }

        /// <summary>The name of the panel's buttons: a press on one is the button's, not a drag.</summary>
        private const string Pressable = "JondoHeroesReforgedPressable";

        /// <summary>
        /// The panel taken anywhere but on its buttons -- its top bar, its frame, a portrait --
        /// and carried with the pointer; the moves and the release are read on the layer, so a
        /// quick pointer leaving the panel does not drop it. A double click puts it back where it
        /// starts, against the right edge.
        /// </summary>
        private static void Draggable(VisualElement panel, VisualElement layer)
        {
            panel.RegisterCallback<PointerDownEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerDownEvent>>(
                new Action<PointerDownEvent>(e =>
                {
                    if (e.target == null || _panel == null) return;
                    for (var on = e.target.TryCast<VisualElement>(); on != null && on.Pointer != panel.Pointer; on = on.hierarchy.parent)
                        if (on.name == Pressable) return;
                    if (e.clickCount >= 2)
                    {
                        _dragging = false;
                        PanelPrefs();
                        _panelX.Value = _panelY.Value = -1f;
                        MelonPreferences.Save();
                        _panel.style.left = new StyleLength(StyleKeyword.Auto);
                        _panel.style.right = new StyleLength(8f);
                        _panel.style.top = new StyleLength(170f);
                        return;
                    }
                    _panel.BringToFront();
                    _dragging = true;
                    _dragFrom = new UnityEngine.Vector2(e.position.x, e.position.y);
                    var at = _panel.worldBound;
                    var origin = layer.worldBound;
                    _panelFrom = new UnityEngine.Vector2(at.x - origin.x, at.y - origin.y);
                })), TrickleDown.NoTrickleDown);
            if (_dragLayer != null && _dragLayer.Pointer == layer.Pointer) return;
            _dragLayer = layer;
            layer.RegisterCallback<PointerMoveEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerMoveEvent>>(
                new Action<PointerMoveEvent>(e =>
                {
                    if (!_dragging) return;
                    PlacePanel(layer, _panelFrom.x + e.position.x - _dragFrom.x, _panelFrom.y + e.position.y - _dragFrom.y);
                })), TrickleDown.TrickleDown);
            layer.RegisterCallback<PointerUpEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerUpEvent>>(
                new Action<PointerUpEvent>(_ =>
                {
                    if (!_dragging) return;
                    _dragging = false;
                    if (_panel == null) return;
                    PanelPrefs();
                    _panelX.Value = _panel.resolvedStyle.left;
                    _panelY.Value = _panel.resolvedStyle.top;
                    MelonPreferences.Save();
                })), TrickleDown.TrickleDown);
        }

        /// <summary>
        /// The panel moved back inside the screen when the game's window is made smaller: a place
        /// kept from a bigger one could leave it out of reach.
        /// </summary>
        private static void KeepPanelInSight()
        {
            if (_panel == null || _panel.panel == null || _dragging) return;
            if (_panel.style.left.keyword == StyleKeyword.Auto) return;
            var layer = _panel.hierarchy.parent;
            if (layer == null) return;
            float x = _panel.resolvedStyle.left, y = _panel.resolvedStyle.top;
            PlacePanel(layer, x, y);
        }

        /// <summary>The panel at a place on the layer, kept inside it.</summary>
        private static void PlacePanel(VisualElement layer, float x, float y)
        {
            if (_panel == null) return;
            float width = layer.resolvedStyle.width, height = layer.resolvedStyle.height;
            float w = _panel.resolvedStyle.width, h = _panel.resolvedStyle.height;
            if (!float.IsNaN(width) && !float.IsNaN(w)) x = Math.Clamp(x, 0f, Math.Max(0f, width - w));
            if (!float.IsNaN(height)) y = Math.Clamp(y, 0f, Math.Max(0f, height - (float.IsNaN(h) || h <= 0f ? 30f : h)));
            _panel.style.right = new StyleLength(StyleKeyword.Auto);
            _panel.style.left = new StyleLength(x);
            _panel.style.top = new StyleLength(y);
        }

        private static VisualElement Member(JsonElement who, long lootTo)
        {
            long id = Long(who, "id");
            bool master = Bool(who, "master");
            var row = new VisualElement();
            row.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
            row.style.height = new StyleLength(96f);
            row.style.marginTop = new StyleLength(4f);

            // His life, upright, filled from the bottom.
            int life = Int(who, "life"), max = Int(who, "maxLife");
            var gauge = new VisualElement();
            gauge.style.width = new StyleLength(7f);
            gauge.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.10f, 0.08f, 0.12f, 1f));
            gauge.style.justifyContent = new StyleEnum<Justify>(Justify.FlexEnd);
            Round(gauge, 2f);
            var fill = new VisualElement();
            fill.style.height = new StyleLength(new Length(max > 0 ? Math.Clamp(100f * life / max, 0f, 100f) : 0f, LengthUnit.Percent));
            fill.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.92f, 0.45f, 0.45f, 1f));
            Round(fill, 2f);
            gauge.Add(fill);
            _fills[id] = fill;
            row.Add(gauge);

            var picture = new VisualElement();
            picture.style.flexGrow = new StyleFloat(1f);
            picture.style.marginLeft = new StyleLength(3f);
            var live = LivePortrait("panel", id, Str(who, "look"), seated: false);
            if (_portraits.TryGetValue(id, out var portrait))
            {
                if (live == null || !HasCharacter(live)) picture.style.backgroundImage = new StyleBackground(portrait);
                picture.style.backgroundSize = new StyleBackgroundSize(new BackgroundSize(BackgroundSizeType.Contain));
            }
            if (live != null)
            {
                // The panel's picture is narrow: fitted to its width, the character came out tiny.
                // A box as wide as it is high, centred, its sides cut off by the picture, and the
                // client sizes him to the height.
                picture.style.overflow = new StyleEnum<Overflow>(Overflow.Hidden);
                live.style.position = new StyleEnum<Position>(Position.Absolute);
                live.style.top = new StyleLength(0f);
                live.style.height = new StyleLength(new Length(100f, LengthUnit.Percent));
                float box = Tune("panelBox", 96f);
                live.style.width = new StyleLength(box);
                live.style.left = new StyleLength(new Length(50f, LengthUnit.Percent));
                live.style.marginLeft = new StyleLength(-box / 2f);
                picture.Add(live);
            }
            if (master) picture.Add(Crown());
            // On the portrait, what the game's party window says of a member, as it writes it: the
            // name above, then a label and its value a line.
            // Read from the latest list as the pointer comes: the panel is not drawn again for life.
            string title = Str(who, "name").ToUpperInvariant();
            HintCard(picture, title, () => CardLines(id) ?? CardLines(who));
            row.Add(picture);

            var tools = new VisualElement();
            tools.style.width = new StyleLength(38f);
            tools.style.justifyContent = new StyleEnum<Justify>(Justify.Center);
            if (!master)
            {
                bool auto = Bool(who, "autoPass");
                tools.Add(Hint(Toggle(Do(() => Act("heroes/autopass", id, new Dictionary<string, object> { ["on"] = auto ? 0 : 1 })), Glyph(0), auto, height: 20f), "hint.auto"));
                bool questSync = Bool(who, "questSync");
                var questButton = Toggle(Do(() => Act("heroes/quests", id, new Dictionary<string, object> { ["on"] = questSync ? 0 : 1 })), Glyph(6), questSync, height: 20f);
                // Red while he is behind his master in a quest: which, and why, on hovering it.
                var lags = QuestLagsOf(who);
                if (lags.Count > 0)
                {
                    questButton.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.72f, 0.16f, 0.14f, 1f));
                    tools.Add(ButtonHint(questButton, () => QuestLagHint(lags), ""));
                }
                else tools.Add(Hint(questButton, "hint.quests"));
            }
            tools.Add(Hint(Toggle(Do(() => Act("heroes/loot", id)), Glyph(1), lootTo == id, height: 20f), "hint.loot"));
            if (!master && !Bool(who, "inFight"))
            {
                string name = Str(who, "name");
                VisualElement play = null;
                play = Toggle(Do(() => TakeInHand(id, name, play)), Glyph(2), false, height: 20f);
                tools.Add(Hint(play, "hint.play"));
            }
            row.Add(tools);
            return row;
        }

        // ─── Taking a hero in hand ───────────────────────────────────────────────────────

        /// <summary>
        /// Plays a hero from here on, at once: the client becomes his, the one it was a hero of
        /// his, the group around him.
        /// </summary>
        /// <remarks>
        /// One request, and the server does the switch in the same connection (HeroSwitch) -- it
        /// sends the hero's selection and his state, and the map's actors anew; the client is the
        /// hero from then on, with no character list in between.
        /// </remarks>
        private static void TakeInHand(long id, string name, VisualElement from)
        {
            HideHint();
            Task.Run(async () =>
            {
                var (code, body) = await AskAsync("heroes/switch", new Dictionary<string, object> { ["id"] = id });
                _toUnity.Enqueue(() =>
                {
                    if (code == 200)
                    {
                        MelonLogger.Msg($"[Heroes Reforged] {name} taken in hand.");
                        // The group as it is now read at once: Tab's next press goes by it.
                        _switchListed = true;
                        Poll();
                        return;
                    }
                    _switchBusy = false;
                    _pendingTabs = 0;
                    string why = body is JsonElement b ? Str(b, "error") : "";
                    MelonLogger.Warning($"[Heroes Reforged] {name} could not be taken in hand: {code} {why}");
                    if (from != null) ShowHint(from, code == 0 ? T("unreachable") : why == "fight" ? T("error.fight") : T("error"));
                });
            });
        }

        // ─── The spell bar's pages for a hero ────────────────────────────────────────────

        /// <summary>Whether heroes are connected: the spell bar's pages turn for them.</summary>
        private static bool _heroesOn;

        /// <summary>Hero character IDs currently connected in the active group.</summary>
        private static readonly HashSet<long> _heroIds = new HashSet<long>();

        /// <summary>Last Hero entity ID whose buff/state window was auto-focused during its turn.</summary>
        private static long _lastAutoBuffEntityId;

        /// <summary>Per-fight cache of active main-state icons per entity ID for CharacterInformation medallion fallback.</summary>
        private static readonly Dictionary<long, Dictionary<int, string>> _entityMainStateIcons = new Dictionary<long, Dictionary<int, string>>();

        /// <summary>Inside RefreshPageIndex for the main bar, heroes connected: the bar is not «a slave's» there.</summary>
        private static int _pagingDepth;

        private static void SpellBarLines(bool heroes) => _heroesOn = heroes;

        /// <summary>
        /// The client does not turn the pages of the bar while it shows a controlled entity's spells
        /// in a fight (UIActionBar, Cpp2IL of 3.6.10.11): the main bar on its spells, when fkg.bgbl()
        /// and m_updateUiFromSlaves, has get_m_currentPageIndex answer 0, set_m_currentPageIndex do
        /// nothing, and RefreshPageIndex hide the arrows (its last page 0). Made for a summon's few
        /// spells; a hero has a whole class's, and those past the first page could not be reached.
        /// While heroes are connected the page is the bar's own spells page, read and written as for
        /// one's own character, and the arrows are reckoned so -- GetItemSlotIndexInGrid already
        /// places slot «page × lines × 12» on it.
        /// </summary>
        private static void WatchActionBar()
        {
            var harmony = new HarmonyLib.Harmony("jondo.heroesreforged.actionbar");
            var bar = typeof(Il2CppCore.UILogic.GameUICore.UIActionBar);
            void Patch(string name, string prefix = null, string postfix = null)
            {
                try
                {
                    var method = HarmonyLib.AccessTools.Method(bar, name);
                    if (method == null) { MelonLogger.Warning($"[Heroes Reforged] UIActionBar.{name} not found."); return; }
                    harmony.Patch(method,
                        prefix: prefix == null ? null : new HarmonyLib.HarmonyMethod(typeof(HeroesReforgedClientMod).GetMethod(prefix)),
                        postfix: postfix == null ? null : new HarmonyLib.HarmonyMethod(typeof(HeroesReforgedClientMod).GetMethod(postfix)));
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[Heroes Reforged] UIActionBar.{name} not watched: {ex.Message}");
                }
            }
            Patch("get_m_currentPageIndex", prefix: nameof(HeroPageRead));
            Patch("set_m_currentPageIndex", prefix: nameof(HeroPageWritten));
            Patch("RefreshPageIndex", prefix: nameof(PageArrowsIn), postfix: nameof(PageArrowsOut));
            Patch("get_m_updateUiFromSlaves", prefix: nameof(NotASlavesBar));
            Patch("AddMissingSpellsAction", prefix: nameof(BlockHeroBarMutation));
            Patch("ClearBarAction", prefix: nameof(BlockHeroBarMutation));
            Patch("OnRemoveSpell", prefix: nameof(BlockHeroBarMutation));
            Patch("ContextMenuRemoveSpell", prefix: nameof(BlockHeroBarMutation));
        }

        private static bool IsControllingHero(Il2CppCore.UILogic.GameUICore.UIActionBar bar)
        {
            try
            {
                if (!_heroesOn || bar == null) return false;
                long played = bar.m_currentPlayedFighterService != null ? bar.m_currentPlayedFighterService.fopw : 0;
                long leader = bar.m_playedCharacterService != null ? bar.m_playedCharacterService.fobk : 0;
                return played > 0 && leader > 0 && played != leader;
            }
            catch { return false; }
        }

        public static bool BlockHeroBarMutation(Il2CppCore.UILogic.GameUICore.UIActionBar __instance)
            => !IsControllingHero(__instance);

        /// <summary>
        /// Returns true when <paramref name="entityId"/> is the Leader, a connected Hero, the currently
        /// played fighter, controlled by the Leader, or summoned by a Hero/Leader (walking SummonerId
        /// with cycle protection).
        /// </summary>
        private static bool IsControlledOrHeroEntity(long entityId, Il2Cpp.ftz deps)
        {
            if (entityId <= 0 || deps == null) return false;
            try
            {
                long leaderId = deps.forv != null ? deps.forv.fobk : 0;
                long currentPlayedId = deps.forj != null ? deps.forj.fopw : 0;
                if (leaderId > 0 && entityId == leaderId) return true;
                if (_heroIds.Contains(entityId)) return true;
                if (currentPlayedId > 0 && currentPlayedId == entityId) return true;

                var entityInfoService = deps.forb;
                if (entityInfoService == null) return false;

                const int maxDepth = 6;
                Span<long> visited = stackalloc long[maxDepth];
                long current = entityId;
                for (int depth = 0; depth < maxDepth; depth++)
                {
                    visited[depth] = current;
                    if (depth > 0)
                    {
                        if ((leaderId > 0 && current == leaderId)
                            || _heroIds.Contains(current)
                            || (currentPlayedId > 0 && current == currentPlayedId))
                            return true;
                    }

                    if (!entityInfoService.bbcq(current, out var info) || info == null) break;
                    if (leaderId > 0 && info.bbbg(Il2Cpp.epo.epj.dpwi, out long controllerId) && controllerId == leaderId)
                        return true;
                    if (!info.bbbg(Il2Cpp.epo.epj.dpvu, out long summonerId) || summonerId <= 0)
                        break;

                    bool seen = false;
                    for (int i = 0; i <= depth; i++)
                    {
                        if (visited[i] == summonerId) { seen = true; break; }
                    }
                    if (seen) break;
                    current = summonerId;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Returns true when <paramref name="casterId"/> shares the same valid combat team and breed
        /// as any controlled/Hero entity currently in fight.
        /// </summary>
        private static bool IsSameAlliedBreedAsAnyHero(long casterId, Il2Cpp.ftz deps)
        {
            if (casterId <= 0 || deps == null) return false;
            try
            {
                var entityInfoService = deps.forb;
                if (entityInfoService == null) return false;
                if (!entityInfoService.bbcq(casterId, out var casterInfo) || casterInfo == null) return false;

                var casterTeam = casterInfo.fodg;
                if ((int)casterTeam < 0) return false;
                if (!casterInfo.bbac(Il2Cpp.epo.epd.dpth, out sbyte casterBreed) || casterBreed <= 0) return false;

                var all = entityInfoService.bbcp();
                if (all == null) return false;

                for (int i = 0; i < all.Count; i++)
                {
                    var info = all[i];
                    if (info == null) continue;
                    long eid = info.fodc;
                    if (eid <= 0) continue;
                    if (info.fodg != casterTeam) continue;
                    if (!info.bbac(Il2Cpp.epo.epd.dpth, out sbyte entityBreed) || entityBreed != casterBreed) continue;
                    if (IsControlledOrHeroEntity(eid, deps)) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Syncs the native fight buffs/states HUD (UiBuffs), BuffUiUtils state icon visibility,
        /// and CharacterInformation main-state medallion for Heroes and their summons.
        /// </summary>
        private static void WatchFightBuffs()
        {
            var harmony = new HarmonyLib.Harmony("jondo.heroesreforged.fightbuffs");
            var uiBuffs = typeof(Il2CppCore.UILogic.Fight.Buffs.UiBuffs);
            void PatchUiBuffs(string name, string postfix)
            {
                try
                {
                    var method = HarmonyLib.AccessTools.Method(uiBuffs, name);
                    if (method == null) { MelonLogger.Warning($"[Heroes Reforged] UiBuffs.{name} not found."); return; }
                    harmony.Patch(method, postfix: new HarmonyLib.HarmonyMethod(typeof(HeroesReforgedClientMod).GetMethod(postfix)));
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[Heroes Reforged] UiBuffs.{name} not watched: {ex.Message}");
                }
            }
            PatchUiBuffs("OnFightTurnStartEvent", nameof(OnBuffsTurnStart));
            PatchUiBuffs("OnFightEndEvent", nameof(OnBuffsFightEnd));
            PatchUiBuffs("OnDisable", nameof(OnBuffsFightEnd));

            var buffUiUtils = typeof(Il2CppCore.UILogic.Fight.Buffs.Utils.BuffUiUtils);
            int buffUtilsOk = 0;
            bool PatchBuffUtils(string label, Type[] parameterTypes, string methodName, string postfix)
            {
                try
                {
                    var method = HarmonyLib.AccessTools.Method(buffUiUtils, methodName, parameterTypes);
                    if (method == null)
                    {
                        MelonLogger.Warning($"[Heroes Reforged] BuffUiUtils.{label} not found.");
                        return false;
                    }
                    harmony.Patch(method, postfix: new HarmonyLib.HarmonyMethod(typeof(HeroesReforgedClientMod).GetMethod(postfix)));
                    MelonLogger.Msg($"[Heroes Reforged] BuffUiUtils.{label} patched.");
                    return true;
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[Heroes Reforged] BuffUiUtils.{label} patch failed: {ex.Message}");
                    return false;
                }
            }
            if (PatchBuffUtils("IsStateIcon(long, long, dyy)", new[] { typeof(long), typeof(long), typeof(Il2Cpp.dyy) }, "IsStateIcon", nameof(PostfixBuffIsStateIcon)))
                buffUtilsOk++;
            if (PatchBuffUtils("ResolveTargetOnlyVisibility(long)", new[] { typeof(long) }, "ResolveTargetOnlyVisibility", nameof(PostfixResolveTargetOnlyVisibility)))
                buffUtilsOk++;
            if (PatchBuffUtils("ResolveCasterOrAlliedBreedOnlyVisibility(long)", new[] { typeof(long) }, "ResolveCasterOrAlliedBreedOnlyVisibility", nameof(PostfixResolveCasterOrAlliedBreedOnlyVisibility)))
                buffUtilsOk++;
            MelonLogger.Msg($"[Heroes Reforged] BuffUiUtils patches registered: {buffUtilsOk}/3.");

            var charInfo = typeof(Il2CppCore.UILogic.MainMenu.CharacterInformation);
            void PatchCharInfo(string label, Type[] parameterTypes, string methodName, string postfix)
            {
                try
                {
                    var method = HarmonyLib.AccessTools.Method(charInfo, methodName, parameterTypes);
                    if (method == null)
                    {
                        MelonLogger.Warning($"[Heroes Reforged] CharacterInformation.{label} not found.");
                        return;
                    }
                    harmony.Patch(method, postfix: new HarmonyLib.HarmonyMethod(typeof(HeroesReforgedClientMod).GetMethod(postfix)));
                    MelonLogger.Msg($"[Heroes Reforged] CharacterInformation.{label} patched.");
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[Heroes Reforged] CharacterInformation.{label} patch failed: {ex.Message}");
                }
            }
            PatchCharInfo("OnEntityStateUpdate(boz)", new[] { typeof(Il2Cpp.boz) }, "OnEntityStateUpdate", nameof(PostfixCharacterEntityStateUpdate));
            PatchCharInfo("OnGameFightTurnStart(bno)", new[] { typeof(Il2Cpp.bno) }, "OnGameFightTurnStart", nameof(PostfixCharacterFightTurnStart));
            PatchCharInfo("OnGameFightEnd()", Type.EmptyTypes, "OnGameFightEnd", nameof(PostfixCharacterFightEnd));
        }

        public static void PostfixBuffIsStateIcon(long targetId, long casterId, Il2Cpp.dyy visibilityMask, ref bool __result)
        {
            try
            {
                if (!_heroesOn || __result) return;
                var deps = Il2CppCore.UILogic.Fight.Buffs.Utils.BuffUiUtils.s_fightDependencyProvider;
                if (deps == null) return;
                if (visibilityMask == Il2Cpp.dyy.dlzc)
                {
                    if (IsControlledOrHeroEntity(targetId, deps)) __result = true;
                }
                else if (visibilityMask == Il2Cpp.dyy.dlzd)
                {
                    if (IsControlledOrHeroEntity(casterId, deps) || IsSameAlliedBreedAsAnyHero(casterId, deps)) __result = true;
                }
            }
            catch { }
        }

        public static void PostfixResolveTargetOnlyVisibility(long targetId, ref bool __result)
        {
            try
            {
                if (!_heroesOn || __result) return;
                var deps = Il2CppCore.UILogic.Fight.Buffs.Utils.BuffUiUtils.s_fightDependencyProvider;
                if (deps == null) return;
                if (IsControlledOrHeroEntity(targetId, deps)) __result = true;
            }
            catch { }
        }

        public static void PostfixResolveCasterOrAlliedBreedOnlyVisibility(long casterId, ref bool __result)
        {
            try
            {
                if (!_heroesOn || __result) return;
                var deps = Il2CppCore.UILogic.Fight.Buffs.Utils.BuffUiUtils.s_fightDependencyProvider;
                if (deps == null) return;
                if (IsControlledOrHeroEntity(casterId, deps) || IsSameAlliedBreedAsAnyHero(casterId, deps)) __result = true;
            }
            catch { }
        }

        private static string GetCachedMainStateIcon(long entityId)
        {
            if (!_entityMainStateIcons.TryGetValue(entityId, out var icons) || icons.Count == 0) return "";
            string last = "";
            foreach (var icon in icons.Values)
            {
                if (!string.IsNullOrEmpty(icon)) last = icon;
            }
            return last;
        }

        private static string ResolveMainStateIconForEntity(long entityId, Il2Cpp.ftz deps)
        {
            try
            {
                var states = deps?.forl?.vro(entityId);
                if (states != null)
                {
                    for (int i = states.Count - 1; i >= 0; i--)
                    {
                        var state = Il2CppCore.DataCenter.Metadata.Spell.SpellStateData.GetSpellStateById(states[i]);
                        if (state != null && state.isMainState && !string.IsNullOrEmpty(state.icon))
                            return state.icon;
                    }
                    return "";
                }
            }
            catch { }
            return GetCachedMainStateIcon(entityId);
        }

        public static void PostfixCharacterEntityStateUpdate(Il2CppCore.UILogic.MainMenu.CharacterInformation __instance, Il2Cpp.boz message)
        {
            try
            {
                if (!_heroesOn || __instance == null || message == null) return;
                var deps = __instance.m_fightDependencyProvider;
                long leaderId = deps?.forv != null ? deps.forv.fobk : 0;
                long entityId = message.fmlh;
                var info = message.fmli;
                if (entityId <= 0 || info.stateId <= 0) return;

                var stateData = Il2CppCore.DataCenter.Metadata.Spell.SpellStateData.GetSpellStateById(info.stateId);
                if (stateData == null || !stateData.isMainState) return;

                bool active = info.status == Il2Cpp.edz.dnil
                    && info.duration != Il2CppCore.Features.Fight.FightStates.State.EntityStateInfo.InvalidDuration;

                if (active && !string.IsNullOrEmpty(stateData.icon))
                {
                    if (!_entityMainStateIcons.TryGetValue(entityId, out var map))
                    {
                        map = new Dictionary<int, string>();
                        _entityMainStateIcons[entityId] = map;
                    }
                    map[info.stateId] = stateData.icon;
                }
                else if (_entityMainStateIcons.TryGetValue(entityId, out var map))
                {
                    map.Remove(info.stateId);
                    if (map.Count == 0) _entityMainStateIcons.Remove(entityId);
                }

                long displayedId = __instance.FighterDisplayedId();
                if (displayedId <= 0) return;

                if (entityId == displayedId && entityId != leaderId)
                {
                    __instance.OnUpdateStateIcon(active ? (stateData.icon ?? "") : ResolveMainStateIconForEntity(displayedId, deps));
                }
                else if (leaderId > 0 && entityId == leaderId && displayedId != leaderId)
                {
                    // Native OnEntityStateUpdate updated the medallion for the Leader while a Hero is displayed; restore the Hero's state icon.
                    __instance.OnUpdateStateIcon(ResolveMainStateIconForEntity(displayedId, deps));
                }
            }
            catch { }
        }

        public static void PostfixCharacterFightTurnStart(Il2CppCore.UILogic.MainMenu.CharacterInformation __instance, Il2Cpp.bno msg)
        {
            try
            {
                if (!_heroesOn || __instance == null) return;
                long displayedId = __instance.FighterDisplayedId();
                string icon = displayedId > 0 ? ResolveMainStateIconForEntity(displayedId, __instance.m_fightDependencyProvider) : "";
                __instance.OnUpdateStateIcon(icon ?? "");
            }
            catch { }
        }

        public static void PostfixCharacterFightEnd()
        {
            _entityMainStateIcons.Clear();
        }

        public static void OnBuffsTurnStart(Il2CppCore.UILogic.Fight.Buffs.UiBuffs __instance, Il2Cpp.jza __0)
        {
            try
            {
                if (!_heroesOn || __instance == null || __instance.m_windowHandler == null) return;
                var deps = __instance.m_fightDependencyProvider;
                long leaderId = deps?.forv != null ? deps.forv.fobk : 0;
                long currentPlayedId = deps?.forj != null ? deps.forj.fopw : 0;
                long turnId = __0 != null ? __0.fzzs : 0;
                if (turnId <= 0) turnId = currentPlayedId;
                if (turnId <= 0) return;

                bool isOurHero = (leaderId <= 0 || turnId != leaderId) && IsControlledOrHeroEntity(turnId, deps);
                if (isOurHero)
                {
                    __instance.m_windowHandler.ReplaceAllWith(turnId);
                    _lastAutoBuffEntityId = turnId;
                }
                else if (leaderId > 0 && turnId == leaderId && _lastAutoBuffEntityId != 0)
                {
                    __instance.m_windowHandler.ReplaceAllWith(leaderId);
                    _lastAutoBuffEntityId = 0;
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[Heroes Reforged] UiBuffs sync warning: {ex.Message}");
            }
        }

        public static void OnBuffsFightEnd()
        {
            _lastAutoBuffEntityId = 0;
            _entityMainStateIcons.Clear();
        }

        /// <summary>The main bar, on its spells, while heroes are connected: the one whose pages are theirs to turn.</summary>
        private static bool HeroPaging(Il2CppCore.UILogic.GameUICore.UIActionBar bar)
        {
            try { return _heroesOn && bar != null && bar.m_id == 0 && Convert.ToInt32(bar.m_currentGridEnum) == 1; }
            catch { return false; }
        }

        public static bool HeroPageRead(Il2CppCore.UILogic.GameUICore.UIActionBar __instance, ref int __result)
        {
            if (!HeroPaging(__instance)) return true;
            __result = __instance.m_pageSpellsIndex;
            return false;
        }

        public static bool HeroPageWritten(Il2CppCore.UILogic.GameUICore.UIActionBar __instance, int value)
        {
            if (!HeroPaging(__instance)) return true;
            __instance.m_pageSpellsIndex = value;
            return false;
        }

        public static void PageArrowsIn(Il2CppCore.UILogic.GameUICore.UIActionBar __instance)
        {
            if (HeroPaging(__instance)) _pagingDepth++;
        }

        public static void PageArrowsOut(Il2CppCore.UILogic.GameUICore.UIActionBar __instance)
        {
            if (_pagingDepth > 0 && HeroPaging(__instance)) _pagingDepth--;
        }

        public static bool NotASlavesBar(ref bool __result)
        {
            if (_pagingDepth <= 0) return true;
            __result = false;
            return false;
        }

        private static VisualElement Toggle(Il2CppSystem.Action click, UnityEngine.Texture2D glyph, bool on, float height = 24f)
        {
            var button = new VisualElement();
            button.name = Pressable;
            button.style.height = new StyleLength(height);
            button.style.marginTop = button.style.marginBottom = new StyleLength(2f);
            button.style.backgroundColor = new StyleColor(on ? new UnityEngine.Color(0.45f, 0.62f, 0.12f, 1f) : new UnityEngine.Color(0.28f, 0.28f, 0.40f, 1f));
            Round(button, 3f);
            var picture = new VisualElement();
            picture.pickingMode = PickingMode.Ignore;
            picture.style.flexGrow = new StyleFloat(1f);
            picture.style.marginTop = picture.style.marginBottom = new StyleLength(2f);
            picture.style.backgroundImage = new StyleBackground(glyph);
            picture.style.backgroundSize = new StyleBackgroundSize(new BackgroundSize(BackgroundSizeType.Contain));
            if (!on) picture.style.opacity = new StyleFloat(0.75f);
            button.Add(picture);
            button.AddManipulator(new Clickable(click).Cast<IManipulator>());
            Lively(button);
            return button;
        }

        // ─── A hero's sheet: his bag, his characteristics, his spells ────────────────────

        private static WindowFigma _sheet;
        private static ScrollView _sheetPage;

        /// <summary>A window of its own for one of a hero's three sheets (0 bag, 1 characteristics, 2 spells).</summary>
        private static void OpenSheet(long id, string name, int view)
        {
            try
            {
                CloseSheet();
                var layer = FindLayer();
                if (layer == null) return;
                float w = layer.resolvedStyle.width, h = layer.resolvedStyle.height;
                const float width = 560f;
                float height = float.IsNaN(h) || h <= 0 ? 560f : Math.Min(560f, h - 60f);
                var window = new WindowFigma(true, name + " · " + T(view == 0 ? "hint.bag" : view == 1 ? "hint.stats" : "hint.spells"), "", true);
                window.showCloseButton = true;
                window.name = "JondoHeroesReforgedSheet";
                window.style.position = new StyleEnum<Position>(Position.Absolute);
                window.style.width = new StyleLength(width);
                window.style.height = new StyleLength(height);
                window.style.left = new StyleLength(float.IsNaN(w) || w <= 0 ? 300f : Math.Max(0f, (w - width) / 2f + 60f));
                window.style.top = new StyleLength(float.IsNaN(h) || h <= 0 ? 100f : Math.Max(0f, (h - height) / 2f + 30f));
                _sheetPage = new ScrollView(ScrollViewMode.Vertical);
                _sheetPage.style.flexGrow = new StyleFloat(1f);
                _sheetPage.style.paddingLeft = _sheetPage.style.paddingRight = new StyleLength(18f);
                _sheetPage.style.paddingTop = new StyleLength(12f);
                _sheetPage.Add(Label(T("loading")));
                window.Add(_sheetPage);
                layer.Add(window);
                window.BringToFront();
                KeepEvents(window);
                var close = window.header?.rightButton;
                if (close != null) close.add_Clicked(Do(CloseSheet));
                _sheet = window;
                Task.Run(async () =>
                {
                    var (code, body) = await AskAsync("heroes/sheet", new Dictionary<string, object> { ["id"] = id });
                    _toUnity.Enqueue(() => ShowSheet(view, code, body));
                });
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[Heroes Reforged] The sheet could not be opened: {ex}");
                CloseSheet();
            }
        }

        private static void CloseSheet()
        {
            try { _sheet?.RemoveFromHierarchy(); } catch { }
            _sheet = null;
            _sheetPage = null;
        }

        private static void ShowSheet(int view, int code, JsonElement? body)
        {
            if (_sheetPage == null) return;
            _sheetPage.Clear();
            if (code != 200 || body is not JsonElement s) { _sheetPage.Add(Label(code == 0 ? T("unreachable") : T("error"))); return; }
            try
            {
                if (view == 1) ShowCharacteristics(s);
                else if (view == 2) ShowSpells(s);
                else ShowBag(s);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[Heroes Reforged] The sheet could not be drawn: {ex}");
                _sheetPage.Add(Label(T("error")));
            }
        }

        /// <summary>
        /// A number with its thousands apart, as the client writes them. By hand: the game runs
        /// with no culture data, and asking for «fr-FR» throws.
        /// </summary>
        private static string Num(long value)
        {
            string digits = Math.Abs(value).ToString(CultureInfo.InvariantCulture);
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < digits.Length; i++)
            {
                if (i > 0 && (digits.Length - i) % 3 == 0) text.Append(Language == "en" ? ',' : ' ');
                text.Append(digits[i]);
            }
            return (value < 0 ? "-" : "") + text;
        }

        /// <summary>A box of the sheets: a dark panel with its title, as the client's windows group things.</summary>
        private static VisualElement Section(string title)
        {
            var box = new VisualElement();
            box.style.marginBottom = new StyleLength(10f);
            box.style.paddingLeft = box.style.paddingRight = new StyleLength(10f);
            box.style.paddingTop = box.style.paddingBottom = new StyleLength(8f);
            box.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.13f, 0.13f, 0.20f, 0.95f));
            Round(box, 4f);
            if (!string.IsNullOrEmpty(title))
            {
                var head = Label(title, 12f, true);
                head.style.color = new StyleColor(new UnityEngine.Color(0.75f, 0.75f, 0.85f, 1f));
                head.style.letterSpacing = new StyleLength(1f);
                box.Add(head);
            }
            _sheetPage.Add(box);
            return box;
        }

        /// <summary>The characteristics as the client's sheet lays them out: experience, points, then the rest by kind.</summary>
        private static void ShowCharacteristics(JsonElement s)
        {
            long xp = Long(s, "xp"), floor = Long(s, "xpFloor"), next = Long(s, "xpNext");
            var top = Section("");
            var who = Label(Str(s, "name"), 16f, true);
            who.style.marginBottom = new StyleLength(0f);
            top.Add(who);
            top.Add(Note(ClassOf(Int(s, "breed")).ToUpperInvariant() + "  ·  " + T("level", Int(s, "level"))));
            var xpLine = Line(null, T("stat.xp"), next > floor ? $"{Num(xp - floor)} / {Num(next - floor)}" : Num(xp));
            xpLine.style.marginTop = new StyleLength(8f);
            top.Add(xpLine);
            top.Add(Gauge(next > floor ? (float)(xp - floor) / (next - floor) : 1f, new UnityEngine.Color(0.85f, 0.85f, 0.25f, 1f)));
            top.Add(Line(null, T("stat.life"), Num(Int(s, "life")) + " / " + Num(Int(s, "maxLife"))));
            top.Add(Gauge(Int(s, "maxLife") > 0 ? (float)Int(s, "life") / Int(s, "maxLife") : 0f, new UnityEngine.Color(0.90f, 0.40f, 0.40f, 1f)));

            var points = Section("");
            var row = new VisualElement();
            row.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
            row.style.justifyContent = new StyleEnum<Justify>(Justify.SpaceAround);
            foreach (var (name, value, color) in new[]
                     {
                         (T("stat.ap"), Int(s, "ap"), new UnityEngine.Color(0.45f, 0.75f, 1f, 1f)),
                         (T("stat.mp"), Int(s, "mp"), new UnityEngine.Color(0.45f, 0.85f, 0.45f, 1f)),
                         ("PO", Int(s, "range"), new UnityEngine.Color(0.40f, 0.85f, 0.80f, 1f)),
                     })
            {
                var one = Label(name + "  " + Num(value), 16f, true);
                one.style.color = new StyleColor(color);
                one.style.marginBottom = new StyleLength(0f);
                row.Add(one);
            }
            points.Add(row);

            var elements = Section(T("hint.stats").ToUpperInvariant());
            foreach (var (name, key, color) in new[]
                     {
                         (T("stat.vitality"), "vitality", new UnityEngine.Color(0.95f, 0.45f, 0.45f, 1f)),
                         (T("stat.wisdom"), "wisdom", new UnityEngine.Color(0.75f, 0.55f, 0.95f, 1f)),
                         (T("stat.strength"), "strength", new UnityEngine.Color(0.80f, 0.60f, 0.35f, 1f)),
                         (T("stat.intelligence"), "intelligence", new UnityEngine.Color(1f, 0.55f, 0.25f, 1f)),
                         (T("stat.chance"), "chance", new UnityEngine.Color(0.40f, 0.70f, 1f, 1f)),
                         (T("stat.agility"), "agility", new UnityEngine.Color(0.45f, 0.85f, 0.45f, 1f)),
                     })
            {
                var line = Line(Dot(color), name, Num(Int(s, key)));
                elements.Add(line);
            }

            var more = Section("");
            foreach (var (name, key) in new[]
                     {
                         (T("stat.initiative"), "initiative"), (T("stat.prospecting"), "prospecting"), (T("stat.power"), "power"),
                         (T("stat.critical"), "critical"), (T("stat.summons"), "summons"),
                     })
                more.Add(Line(null, name, Num(Int(s, key))));
            var resist = s.TryGetProperty("resist", out var r) ? r.EnumerateArray().Select(v => v.GetInt32()).ToArray() : new int[5];
            if (resist.Length == 5) more.Add(Note(T("stat.resistValues", resist[0], resist[1], resist[2], resist[3], resist[4])));

            var foot = Section("");
            foot.Add(Line(null, T("stat.points"), Num(Int(s, "points"))));
            foot.Add(Line(null, T("stat.kamas"), Num(Long(s, "kamas"))));
        }

        /// <summary>The spells as the client's spell book shows them: two columns of cards, each its icon and its name.</summary>
        private static void ShowSpells(JsonElement s)
        {
            var spells = s.TryGetProperty("spells", out var list) ? list.EnumerateArray().ToList() : new List<JsonElement>();
            if (spells.Count == 0) { _sheetPage.Add(Label(T("nothing"))); return; }
            var grid = new VisualElement();
            grid.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
            grid.style.flexWrap = new StyleEnum<Wrap>(Wrap.Wrap);
            foreach (var spell in spells)
            {
                int spellId = Int(spell, "id");
                var (spellName, icon) = SpellOf(spellId);
                var card = new VisualElement();
                card.style.width = new StyleLength(new Length(48f, LengthUnit.Percent));
                card.style.marginRight = new StyleLength(new Length(2f, LengthUnit.Percent));
                card.style.marginBottom = new StyleLength(6f);
                card.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
                card.style.alignItems = new StyleEnum<Align>(Align.Center);
                card.style.paddingLeft = card.style.paddingRight = new StyleLength(4f);
                card.style.height = new StyleLength(38f);
                card.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.17f, 0.18f, 0.29f, 1f));
                card.style.borderTopWidth = card.style.borderBottomWidth = card.style.borderLeftWidth = card.style.borderRightWidth = new StyleFloat(1f);
                var edge = new UnityEngine.Color(0.32f, 0.33f, 0.48f, 1f);
                card.style.borderTopColor = card.style.borderBottomColor = card.style.borderLeftColor = card.style.borderRightColor = new StyleColor(edge);
                Round(card, 4f);
                card.Add(IconTile(Il2CppCore.UILogic.Admin.AdminSelectItemUI.ResourceType.Spell, icon, 30f));
                var name = Label(spellName ?? ("#" + spellId), 12f, true);
                name.style.marginBottom = new StyleLength(0f);
                name.style.flexShrink = new StyleFloat(1f);
                card.Add(name);
                grid.Add(card);
            }
            _sheetPage.Add(grid);
        }

        /// <summary>The bag as the client's inventory shows it: what he wears, then a grid of tiles with their quantities.</summary>
        private static void ShowBag(JsonElement s)
        {
            var items = s.TryGetProperty("items", out var all) ? all.EnumerateArray().ToList() : new List<JsonElement>();
            const int Bag = 63;
            foreach (var (title, part) in new[]
                     {
                         (T("equipped"), items.Where(i => Int(i, "position") != Bag).OrderBy(i => Int(i, "position")).ToList()),
                         (T("bagged"), items.Where(i => Int(i, "position") == Bag).ToList()),
                     })
            {
                var box = Section(title);
                if (part.Count == 0) { box.Add(Note(T("nothing"))); continue; }
                var grid = new VisualElement();
                grid.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
                grid.style.flexWrap = new StyleEnum<Wrap>(Wrap.Wrap);
                foreach (var item in part)
                {
                    int gid = Int(item, "gid"), quantity = Int(item, "quantity");
                    var (itemName, icon) = ItemOf(gid);
                    var cell = new VisualElement();
                    cell.style.width = cell.style.height = new StyleLength(54f);
                    cell.style.marginRight = cell.style.marginBottom = new StyleLength(5f);
                    cell.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.16f, 0.17f, 0.27f, 1f));
                    cell.style.borderTopWidth = cell.style.borderBottomWidth = cell.style.borderLeftWidth = cell.style.borderRightWidth = new StyleFloat(1f);
                    var edge = new UnityEngine.Color(0.30f, 0.31f, 0.45f, 1f);
                    cell.style.borderTopColor = cell.style.borderBottomColor = cell.style.borderLeftColor = cell.style.borderRightColor = new StyleColor(edge);
                    cell.style.alignItems = new StyleEnum<Align>(Align.Center);
                    cell.style.justifyContent = new StyleEnum<Justify>(Justify.Center);
                    Round(cell, 3f);
                    var tile = IconTile(Il2CppCore.UILogic.Admin.AdminSelectItemUI.ResourceType.Item, icon, 44f);
                    tile.style.marginRight = new StyleLength(0f);
                    cell.Add(tile);
                    if (quantity > 1)
                    {
                        var count = Label(Num(quantity), 11f, true);
                        count.pickingMode = PickingMode.Ignore;
                        count.style.position = new StyleEnum<Position>(Position.Absolute);
                        count.style.left = new StyleLength(3f);
                        count.style.top = new StyleLength(1f);
                        count.style.marginBottom = new StyleLength(0f);
                        cell.Add(count);
                    }
                    string named = itemName ?? ("#" + gid);
                    HintText(cell, () => quantity > 1 ? $"{named} x{Num(quantity)}" : named);
                    grid.Add(cell);
                }
                box.Add(grid);
            }
            var purse = Section("");
            purse.Add(Line(null, T("stat.kamas"), Num(Long(s, "kamas"))));
        }

        private static VisualElement Gauge(float share, UnityEngine.Color color)
        {
            var bar = new VisualElement();
            bar.style.height = new StyleLength(6f);
            bar.style.marginBottom = new StyleLength(6f);
            bar.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.08f, 0.08f, 0.12f, 1f));
            Round(bar, 2f);
            var fill = new VisualElement();
            fill.style.width = new StyleLength(new Length(Math.Clamp(share, 0f, 1f) * 100f, LengthUnit.Percent));
            fill.style.flexGrow = new StyleFloat(0f);
            fill.style.height = new StyleLength(new Length(100f, LengthUnit.Percent));
            fill.style.backgroundColor = new StyleColor(color);
            Round(fill, 2f);
            bar.Add(fill);
            return bar;
        }

        private static VisualElement Dot(UnityEngine.Color color)
        {
            var dot = new VisualElement();
            dot.style.width = dot.style.height = new StyleLength(12f);
            dot.style.marginRight = new StyleLength(10f);
            dot.style.backgroundColor = new StyleColor(color);
            Round(dot, 6f);
            return dot;
        }

        /// <summary>A line of a sheet: an icon or none, a name, a value on the right.</summary>
        private static VisualElement Line(VisualElement icon, string name, string value)
        {
            var row = new VisualElement();
            row.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
            row.style.alignItems = new StyleEnum<Align>(Align.Center);
            row.style.minHeight = new StyleLength(26f);
            row.style.marginBottom = new StyleLength(2f);
            if (icon != null) row.Add(icon);
            var left = Label(name, 13f);
            left.style.flexGrow = new StyleFloat(1f);
            left.style.marginBottom = new StyleLength(0f);
            row.Add(left);
            var right = Label(value, 13f, true);
            right.style.marginBottom = new StyleLength(0f);
            row.Add(right);
            return row;
        }

        private static (string Name, int Icon) SpellOf(int id)
        {
            try
            {
                var data = Il2CppCore.DataCenter.DataCenterModule.spellsDataRoot?.GetSpellById(id);
                return data == null ? (null, 0) : (data.name, data.iconId);
            }
            catch { return (null, 0); }
        }

        private static (string Name, int Icon) ItemOf(int gid)
        {
            try
            {
                var data = Il2CppCore.DataCenter.DataCenterModule.itemsDataRoot?.GetItemById(gid);
                return data == null ? (null, 0) : (data.name, data.iconId);
            }
            catch { return (null, 0); }
        }

        private static readonly Dictionary<Il2CppCore.UILogic.Admin.AdminSelectItemUI.ResourceType, Il2CppAnkama.AddressableUtilities.Runtime.AddressableEntryType> _iconTypes =
            new Dictionary<Il2CppCore.UILogic.Admin.AdminSelectItemUI.ResourceType, Il2CppAnkama.AddressableUtilities.Runtime.AddressableEntryType>();
        private static bool _noIcons;

        /// <summary>An item's or a spell's picture in a tile of the client's own, as JondoFix's item window draws them.</summary>
        private static VisualElement IconTile(Il2CppCore.UILogic.Admin.AdminSelectItemUI.ResourceType kind, int iconId, float size = 28f)
        {
            var place = new VisualElement();
            place.style.width = place.style.height = new StyleLength(size);
            place.style.marginRight = new StyleLength(8f);
            place.style.flexShrink = new StyleFloat(0f);
            place.style.overflow = new StyleEnum<Overflow>(Overflow.Hidden);
            place.pickingMode = PickingMode.Ignore;
            if (_noIcons || iconId <= 0) return place;
            try
            {
                if (!_iconTypes.TryGetValue(kind, out var type))
                    _iconTypes[kind] = type = Il2CppCore.UILogic.Admin.AdminSelectItemUI.FindIconAddressableEntryType(kind);
                var tile = new Il2CppCore.UILogic.Components.Slots.Tile();
                tile.imgAddress = new Il2CppAnkama.AddressableUtilities.Runtime.AddressableEntry(type, iconId);
                tile.pickingMode = PickingMode.Ignore;
                tile.style.width = tile.style.height = new StyleLength(size);
                place.Add(tile);
            }
            catch (Exception ex)
            {
                _noIcons = true;
                MelonLogger.Warning($"[Heroes Reforged] No icons in the sheets: {ex.Message}");
            }
            return place;
        }

        // ─── The hints ───────────────────────────────────────────────────────────────────

        private static VisualElement _hint;

        /// <summary>A line saying what the button does, above it while the pointer is on it, its key beside.</summary>
        private static VisualElement Hint(VisualElement target, string key) => ButtonHint(target, () => T(key), KeysOf(key));

        /// <summary>The same with any text, worked out as the pointer comes.</summary>
        private static VisualElement HintText(VisualElement target, Func<string> text)
        {
            try
            {
                target.RegisterCallback<PointerEnterEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerEnterEvent>>(
                    new Action<PointerEnterEvent>(_ => ShowHint(target, text()))), TrickleDown.NoTrickleDown);
                target.RegisterCallback<PointerLeaveEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerLeaveEvent>>(
                    new Action<PointerLeaveEvent>(_ => HideHint())), TrickleDown.NoTrickleDown);
            }
            catch { }
            return target;
        }

        private static void ShowHint(VisualElement target, string text)
        {
            try
            {
                var layer = FindLayer();
                if (layer == null) return;
                if (_hint == null || _hint.panel == null)
                {
                    _hint = new VisualElement();
                    _hint.name = "JondoHeroesReforgedHint";
                    _hint.pickingMode = PickingMode.Ignore;
                    _hint.style.position = new StyleEnum<Position>(Position.Absolute);
                    _hint.style.paddingLeft = _hint.style.paddingRight = new StyleLength(10f);
                    _hint.style.paddingTop = _hint.style.paddingBottom = new StyleLength(5f);
                    // The game's hints: a dark slate box, rounded, with no edge drawn.
                    _hint.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.12f, 0.12f, 0.17f, 0.96f));
                    Round(_hint, 5f);
                    _hint.RegisterCallback<GeometryChangedEvent>(DelegateSupport.ConvertDelegate<EventCallback<GeometryChangedEvent>>(
                        new Action<GeometryChangedEvent>(_ => { try { PlaceAbove(); } catch { } })), TrickleDown.NoTrickleDown);
                    layer.Add(_hint);
                }
                // A label a line: one label with line breaks in it is measured one line high, and
                // the rest spilled out of the box.
                _hint.Clear();
                string[] lines = (text ?? "").Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = Label(lines[i], 12f, i == 0 && lines.Length > 1);
                    line.pickingMode = PickingMode.Ignore;
                    line.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.NoWrap);
                    line.style.marginBottom = new StyleLength(i == 0 && lines.Length > 1 ? 3f : 0f);
                    _hint.Add(line);
                }
                // On its left: the group panel stands against the screen's right edge. What the
                // buttons' hints set (ShowButtonHint) undone.
                var at = target.worldBound;
                float width = layer.resolvedStyle.width;
                _hintAbove = null;
                _hint.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Column);
                _hint.style.alignItems = new StyleEnum<Align>(Align.FlexStart);
                _hint.style.left = new StyleLength(StyleKeyword.Auto);
                _hint.style.bottom = new StyleLength(StyleKeyword.Auto);
                _hint.style.translate = new StyleTranslate(StyleKeyword.Null);
                _hint.style.right = new StyleLength(Math.Max(0f, (float.IsNaN(width) ? 0f : width) - at.xMin + 6f));
                _hint.style.top = new StyleLength(at.yMin);
                _hint.style.display = new StyleEnum<DisplayStyle>(DisplayStyle.Flex);
                _hint.BringToFront();
            }
            catch { }
        }

        /// <summary>
        /// A member's card, as the game's party window writes it on its portraits: the name in
        /// capitals, pale, then «label : value» a line, the value white and bold.
        /// </summary>
        private static void HintCard(VisualElement target, string title, Func<List<(string Label, string Value)>> lines)
        {
            try
            {
                target.RegisterCallback<PointerEnterEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerEnterEvent>>(
                    new Action<PointerEnterEvent>(_ => ShowCard(target, title, lines()))), TrickleDown.NoTrickleDown);
                target.RegisterCallback<PointerLeaveEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerLeaveEvent>>(
                    new Action<PointerLeaveEvent>(_ => HideHint())), TrickleDown.NoTrickleDown);
            }
            catch { }
        }

        private static void ShowCard(VisualElement target, string title, List<(string Label, string Value)> lines)
        {
            ShowHint(target, "");
            try
            {
                if (_hint == null || _hint.panel == null) return;
                _hint.Clear();
                var pale = new UnityEngine.Color(0.66f, 0.68f, 0.78f, 1f);
                var head = Label(title, 12f);
                head.pickingMode = PickingMode.Ignore;
                head.style.color = new StyleColor(pale);
                head.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.NoWrap);
                head.style.marginBottom = new StyleLength(4f);
                head.style.alignSelf = new StyleEnum<Align>(Align.FlexStart);
                head.style.unityTextAlign = new StyleEnum<UnityEngine.TextAnchor>(UnityEngine.TextAnchor.MiddleLeft);
                _hint.Add(head);
                foreach (var (label, value) in lines)
                {
                    var row = new VisualElement();
                    row.pickingMode = PickingMode.Ignore;
                    row.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
                    row.style.marginBottom = new StyleLength(1f);
                    // A space that does not break: a label's last plain space is trimmed off.
                    var name = Label(label + " : ", 13f);
                    name.pickingMode = PickingMode.Ignore;
                    name.style.color = new StyleColor(pale);
                    name.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.NoWrap);
                    name.style.marginBottom = new StyleLength(0f);
                    var it = Label(value, 13f, true);
                    it.pickingMode = PickingMode.Ignore;
                    it.style.color = new StyleColor(UnityEngine.Color.white);
                    it.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.NoWrap);
                    it.style.marginBottom = new StyleLength(0f);
                    row.Add(name);
                    row.Add(it);
                    _hint.Add(row);
                }
            }
            catch { }
        }

        /// <summary>The keys a button's hint shows beside its words, as the game's do: none for most.</summary>
        private static string KeysOf(string key) => key switch
        {
            "hint.window" => "Ctrl + Tab",
            "hint.play" => "Tab",
            _ => null,
        };

        /// <summary>The quests a hero stayed behind his master in, as the server's list names them.</summary>
        private static List<(int Quest, string Reason, int Item, int Count)> QuestLagsOf(JsonElement who)
        {
            var lags = new List<(int, string, int, int)>();
            if (!who.TryGetProperty("questLag", out var all) || all.ValueKind != JsonValueKind.Array) return lags;
            foreach (var lag in all.EnumerateArray())
                lags.Add((Int(lag, "quest"), Str(lag, "reason"), Int(lag, "item"), Int(lag, "count")));
            return lags;
        }

        /// <summary>The red quests button's hint: each quest, by the client's own name, and why.</summary>
        private static string QuestLagHint(List<(int Quest, string Reason, int Item, int Count)> lags)
        {
            var text = new System.Text.StringBuilder(T("hint.quests")).Append('\n').Append(T("quests.behind"));
            foreach (var (quest, reason, item, count) in lags)
            {
                string why = reason == "missingitems"
                    ? T("quests.why.missingitems", count, ItemOf(item).Name ?? "#" + item)
                    : T("quests.why." + reason);
                text.Append('\n').Append(T("quests.line", QuestNameOf(quest), why));
            }
            return text.ToString();
        }

        /// <summary>The heroes' quest lags already told in the alert, so that each is told once.</summary>
        private static readonly HashSet<string> _lagsTold = new HashSet<string>();

        private static VisualElement _alert;

        /// <summary>
        /// A hero who stayed behind his master in a quest, told in a window to close -- hard to miss,
        /// as asked in Keka-Bron/JondoEmu#206 --, once per lag: his quests button stays red after it.
        /// A lag gone and come back again is told again.
        /// </summary>
        private static void WatchQuestLags()
        {
            var now = new HashSet<string>();
            var fresh = new List<string>();
            if (_list is JsonElement list && list.TryGetProperty("characters", out var all))
            {
                foreach (var who in all.EnumerateArray())
                {
                    if (!Bool(who, "hero")) continue;
                    foreach (var (quest, reason, item, count) in QuestLagsOf(who))
                    {
                        string key = $"{Long(who, "id")}:{quest}:{reason}:{item}:{count}";
                        now.Add(key);
                        if (_lagsTold.Contains(key)) continue;
                        string why = reason == "missingitems"
                            ? T("quests.why.missingitems", count, ItemOf(item).Name ?? "#" + item)
                            : T("quests.why." + reason);
                        fresh.Add(T("alert.line", Str(who, "name"), QuestNameOf(quest), why));
                    }
                }
            }
            _lagsTold.IntersectWith(now);
            _lagsTold.UnionWith(now);
            if (fresh.Count > 0) ShowQuestAlert(fresh);
        }

        private static void ShowQuestAlert(List<string> lines)
        {
            var layer = FindLayer();
            if (layer == null) return;
            InstallInputGuard();
            // One window: what comes while it is open is added to it.
            if (_alert == null || _alert.panel == null)
            {
                float w = layer.resolvedStyle.width, h = layer.resolvedStyle.height;
                const float width = 520f;
                var window = new WindowFigma(true, T("alert.title"), "", true);
                window.showCloseButton = true;
                window.name = "JondoHeroesReforgedQuestAlert";
                window.style.position = new StyleEnum<Position>(Position.Absolute);
                window.style.width = new StyleLength(width);
                window.style.left = new StyleLength(float.IsNaN(w) || w <= 0 ? 300f : Math.Max(0f, (w - width) / 2f));
                window.style.top = new StyleLength(float.IsNaN(h) || h <= 0 ? 200f : Math.Max(0f, h / 2f - 140f));

                var body = new VisualElement();
                body.name = "lines";
                body.style.paddingLeft = body.style.paddingRight = new StyleLength(18f);
                body.style.paddingTop = new StyleLength(14f);
                window.Add(body);

                var after = Note(T("alert.after"));
                after.style.paddingLeft = after.style.paddingRight = new StyleLength(18f);
                after.style.marginTop = new StyleLength(6f);
                window.Add(after);

                var footer = new VisualElement();
                footer.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
                footer.style.justifyContent = new StyleEnum<Justify>(Justify.Center);
                footer.style.paddingTop = footer.style.paddingBottom = new StyleLength(12f);
                footer.Add(Button(Do(CloseQuestAlert), T("alert.ok"), strong: true, enabled: true));
                window.Add(footer);

                layer.Add(window);
                KeepEvents(window);
                var close = window.header?.rightButton;
                if (close != null) close.add_Clicked(Do(CloseQuestAlert));
                _alert = window;
            }
            var into = UQueryExtensions.Q(_alert, "lines", (string)null);
            foreach (string line in lines)
            {
                var label = Label(line, 13f);
                label.style.color = new StyleColor(Red);
                into?.Add(label);
            }
            _alert.BringToFront();
        }

        private static void CloseQuestAlert()
        {
            try { _alert?.RemoveFromHierarchy(); } catch { }
            _alert = null;
        }

        private static string QuestNameOf(int quest)
        {
            try
            {
                string name = Il2CppCore.DataCenter.DataCenterModule.questsDataRoot?.GetQuestById(quest)?.name;
                if (!string.IsNullOrEmpty(name)) return name;
            }
            catch { }
            return "#" + quest;
        }

        /// <summary>
        /// A button's hint as the game writes its buttons': the words, then the key in a box of its
        /// own when it has one, above the button and centred on it.
        /// </summary>
        private static VisualElement ButtonHint(VisualElement target, Func<string> text, string keys)
        {
            try
            {
                target.RegisterCallback<PointerEnterEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerEnterEvent>>(
                    new Action<PointerEnterEvent>(_ => ShowButtonHint(target, text(), keys))), TrickleDown.NoTrickleDown);
                target.RegisterCallback<PointerLeaveEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerLeaveEvent>>(
                    new Action<PointerLeaveEvent>(_ => HideHint())), TrickleDown.NoTrickleDown);
            }
            catch { }
            return target;
        }

        private static void ShowButtonHint(VisualElement target, string text, string keys)
        {
            ShowHint(target, text);
            try
            {
                if (_hint == null || _hint.panel == null) return;
                // The words and the key's box side by side -- but a hint of several lines keeps its
                // lines one under the other (ShowHint): side by side they ran into one, off the screen.
                bool lines = (text ?? "").Contains('\n');
                _hint.style.flexDirection = new StyleEnum<FlexDirection>(lines ? FlexDirection.Column : FlexDirection.Row);
                _hint.style.alignItems = new StyleEnum<Align>(lines ? Align.FlexStart : Align.Center);
                if (!string.IsNullOrEmpty(keys))
                {
                    var key = new VisualElement();
                    key.pickingMode = PickingMode.Ignore;
                    key.style.marginLeft = new StyleLength(8f);
                    key.style.paddingLeft = key.style.paddingRight = new StyleLength(5f);
                    key.style.paddingTop = key.style.paddingBottom = new StyleLength(1f);
                    key.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.30f, 0.30f, 0.42f, 1f));
                    Round(key, 3f);
                    var words = Label(keys, 11f);
                    words.pickingMode = PickingMode.Ignore;
                    words.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.NoWrap);
                    words.style.marginBottom = new StyleLength(0f);
                    key.Add(words);
                    _hint.Add(key);
                }

                // Above the button, its middle on the button's -- placed once its size is known.
                _hintAbove = target.worldBound;
                PlaceAbove();
            }
            catch { }
        }

        /// <summary>The button a button's hint stands above, until another hint is shown.</summary>
        private static UnityEngine.Rect? _hintAbove;

        /// <summary>
        /// A button's hint above it and centred on it, kept inside the screen: pushed left off the
        /// right edge -- the group panel stands against it --, below the button when there is no
        /// room above. Done again as the hint's size comes (its GeometryChangedEvent).
        /// </summary>
        private static void PlaceAbove()
        {
            if (_hintAbove is not UnityEngine.Rect at || _hint == null) return;
            var layer = _hint.hierarchy.parent;
            if (layer == null) return;
            float w = _hint.resolvedStyle.width, h = _hint.resolvedStyle.height;
            if (float.IsNaN(w) || float.IsNaN(h)) { w = 0f; h = 0f; }
            var origin = layer.worldBound;
            float lw = layer.resolvedStyle.width;
            float x = at.center.x - origin.x - w / 2f;
            if (!float.IsNaN(lw)) x = Math.Min(x, lw - w - 4f);
            x = Math.Max(4f, x);
            float y = at.yMin - origin.y - h - 4f;
            if (y < 4f) y = at.yMax - origin.y + 4f;
            _hint.style.translate = new StyleTranslate(StyleKeyword.Null);
            _hint.style.right = new StyleLength(StyleKeyword.Auto);
            _hint.style.bottom = new StyleLength(StyleKeyword.Auto);
            _hint.style.left = new StyleLength(x);
            _hint.style.top = new StyleLength(y);
        }

        private static void HideHint()
        {
            try { if (_hint != null) _hint.style.display = new StyleEnum<DisplayStyle>(DisplayStyle.None); } catch { }
        }

        // ─── The panel's glyphs: a sword, a sack, a «play» ───────────────────────────────

        private static readonly UnityEngine.Texture2D[] _glyphs = new UnityEngine.Texture2D[7];

        /// <summary>
        /// A glyph, drawn here white with a dark edge: 0 the automatic pass (a sword), 1 the loot
        /// recipient (a tied sack), 2 taking him in hand (a «play»), 3 his bag (a chest), 4 his
        /// characteristics (three bars), 5 his spells (a star), 6 quest sharing (a checklist).
        /// </summary>
        private static UnityEngine.Texture2D Glyph(int which)
        {
            if (_glyphs[which] != null) return _glyphs[which];
            const int size = 32;
            var edge = new UnityEngine.Color(0.16f, 0.09f, 0.05f, 1f);
            var texture = new UnityEngine.Texture2D(size, size, UnityEngine.TextureFormat.RGBA32, false);
            for (int py = 0; py < size; py++)
                for (int px = 0; px < size; px++)
                {
                    float r = 0, g = 0, b = 0, a = 0;
                    for (int sy = 0; sy < 3; sy++)
                        for (int sx = 0; sx < 3; sx++)
                        {
                            float x = px + (sx + 0.5f) / 3f, y = py + (sy + 0.5f) / 3f;
                            float d = which switch
                            {
                                0 => Sword(x, y), 1 => Sack(x, y), 2 => Play(x, y),
                                3 => Chest(x, y), 4 => Bars(x, y), 5 => Star(x, y), _ => Box(x, y, 16f, 16f, 10f, 12f),
                            };
                            UnityEngine.Color c;
                            if ((which == 1 && Knot(x, y)) || (which == 3 && d < -1.1f && ChestLines(x, y))
                                || (which == 6 && QuestLines(x, y))) c = edge;
                            else if (d < -1.1f) c = UnityEngine.Color.white;
                            else if (d < 0.5f) c = edge;
                            else continue;
                            r += c.r; g += c.g; b += c.b; a += 1f;
                        }
                    texture.SetPixel(px, size - 1 - py, a > 0 ? new UnityEngine.Color(r / a, g / a, b / a, a / 9f) : new UnityEngine.Color(0, 0, 0, 0));
                }
            texture.Apply();
            texture.wrapMode = UnityEngine.TextureWrapMode.Clamp;
            texture.hideFlags = UnityEngine.HideFlags.DontUnloadUnusedAsset;
            return _glyphs[which] = texture;
        }

        private static bool QuestLines(float x, float y)
            => Box(x, y, 16f, 10f, 6f, 1f) < 0f
               || Capsule(x, y, 11f, 17f, 14f, 21f, 1f) < 0f
               || Capsule(x, y, 14f, 21f, 21f, 15f, 1f) < 0f;

        private static float Circle(float x, float y, float cx, float cy, float r)
            => (float)Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) - r;

        private static float Capsule(float x, float y, float ax, float ay, float bx, float by, float r)
        {
            float px = x - ax, py = y - ay, dx = bx - ax, dy = by - ay;
            float h = Math.Clamp((px * dx + py * dy) / (dx * dx + dy * dy), 0f, 1f);
            float qx = px - dx * h, qy = py - dy * h;
            return (float)Math.Sqrt(qx * qx + qy * qy) - r;
        }

        private static float Ellipse(float x, float y, float cx, float cy, float rx, float ry)
        {
            float dx = (x - cx) / rx, dy = (y - cy) / ry;
            return ((float)Math.Sqrt(dx * dx + dy * dy) - 1f) * Math.Min(rx, ry);
        }

        private static float Box(float x, float y, float cx, float cy, float hw, float hh)
        {
            float qx = Math.Abs(x - cx) - hw, qy = Math.Abs(y - cy) - hh;
            float ox = Math.Max(qx, 0f), oy = Math.Max(qy, 0f);
            return (float)Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0f);
        }

        /// <summary>A sword, point up and right: blade, guard, grip and pommel.</summary>
        private static float Sword(float x, float y)
        {
            float d = Capsule(x, y, 11.5f, 20.5f, 25f, 7f, 2.7f);
            d = Math.Min(d, Capsule(x, y, 6.5f, 16.5f, 15.5f, 25.5f, 2.3f));
            d = Math.Min(d, Capsule(x, y, 11f, 21f, 6.5f, 25.5f, 2.2f));
            return Math.Min(d, Circle(x, y, 5.5f, 26.5f, 3f));
        }

        /// <summary>A purse: a round body, its neck, its mouth flared.</summary>
        private static float Sack(float x, float y)
        {
            float d = Ellipse(x, y, 16f, 21.5f, 10.5f, 8.5f);
            d = Math.Min(d, Box(x, y, 16f, 12.8f, 3.4f, 2.4f));
            return Math.Min(d, Ellipse(x, y, 16f, 8.3f, 6.5f, 3.2f));
        }

        /// <summary>The tie round the purse's neck, in the edge's colour.</summary>
        private static bool Knot(float x, float y) => Capsule(x, y, 12f, 13.2f, 20f, 13.2f, 1.1f) < 0f;

        /// <summary>A chest: its body and its lid, a little rounded.</summary>
        private static float Chest(float x, float y)
            => Math.Min(Box(x, y, 16f, 20f, 11f, 7f) - 1f, Box(x, y, 16f, 10.5f, 11f, 3.5f) - 1.5f);

        /// <summary>The chest's lid line and its lock, in the edge's colour.</summary>
        private static bool ChestLines(float x, float y)
            => Math.Abs(y - 14f) < 0.8f || Box(x, y, 16f, 15f, 2f, 2.6f) < 0f;

        /// <summary>Three bars side by side, of three heights: the characteristics.</summary>
        private static float Bars(float x, float y)
        {
            float d = Box(x, y, 8.5f, 21.5f, 2.6f, 5.5f) - 0.6f;
            d = Math.Min(d, Box(x, y, 16f, 16.5f, 2.6f, 10.5f) - 0.6f);
            return Math.Min(d, Box(x, y, 23.5f, 19f, 2.6f, 8f) - 0.6f);
        }

        /// <summary>A four-pointed star, its points long and thin: the spells.</summary>
        private static float Star(float x, float y)
        {
            float dx = Math.Abs(x - 16f), dy = Math.Abs(y - 16f);
            // Within each quarter, the star's edge runs from a point's tip to the waist between them.
            float d = Math.Min(Capsule(dx, dy, 0f, 0f, 0f, 13f, 2.2f), Capsule(dx, dy, 0f, 0f, 13f, 0f, 2.2f));
            float waist = ((dx + dy) - 9f) * 0.75f;
            return Math.Min(d, waist);
        }

        /// <summary>A «play» triangle pointing right, its corners rounded.</summary>
        private static float Play(float x, float y)
        {
            float[] vx = { 10f, 10f, 25f }, vy = { 7f, 25f, 16f };
            float best = float.MaxValue;
            int positive = 0, negative = 0;
            for (int i = 0; i < 3; i++)
            {
                int j = (i + 1) % 3;
                float ex = vx[j] - vx[i], ey = vy[j] - vy[i], wx = x - vx[i], wy = y - vy[i];
                float h = Math.Clamp((wx * ex + wy * ey) / (ex * ex + ey * ey), 0f, 1f);
                float qx = wx - ex * h, qy = wy - ey * h;
                best = Math.Min(best, qx * qx + qy * qy);
                if (ex * wy - ey * wx >= 0) positive++; else negative++;
            }
            float d = (float)Math.Sqrt(best);
            return (positive == 3 || negative == 3 ? -d : d) - 1.2f;
        }

        private static VisualElement Tool(Il2CppSystem.Action click, string text)
        {
            var tool = new VisualElement();
            tool.name = Pressable;
            tool.style.width = new StyleLength(24f);
            tool.style.height = new StyleLength(20f);
            tool.style.justifyContent = new StyleEnum<Justify>(Justify.Center);
            tool.style.backgroundColor = new StyleColor(new UnityEngine.Color(0.30f, 0.30f, 0.44f, 1f));
            Round(tool, 3f);
            var label = Label(text, 12f, true);
            label.style.unityTextAlign = new StyleEnum<UnityEngine.TextAnchor>(UnityEngine.TextAnchor.MiddleCenter);
            label.style.marginBottom = new StyleLength(0f);
            tool.Add(label);
            tool.AddManipulator(new Clickable(click).Cast<IManipulator>());
            Lively(tool);
            return tool;
        }

        private static VisualElement Crown()
        {
            var crown = new VisualElement();
            crown.style.position = new StyleEnum<Position>(Position.Absolute);
            crown.style.left = new StyleLength(10f);
            crown.style.top = new StyleLength(10f);
            crown.style.width = new StyleLength(14f);
            crown.style.height = new StyleLength(10f);
            crown.style.backgroundColor = new StyleColor(Gold);
            crown.style.borderBottomLeftRadius = crown.style.borderBottomRightRadius = new StyleLength(2f);
            crown.style.borderTopLeftRadius = crown.style.borderTopRightRadius = new StyleLength(5f);
            return crown;
        }

        private static VisualElement Light(bool on)
        {
            var light = new VisualElement();
            light.style.position = new StyleEnum<Position>(Position.Absolute);
            light.style.right = new StyleLength(12f);
            light.style.top = new StyleLength(12f);
            light.style.width = light.style.height = new StyleLength(8f);
            light.style.backgroundColor = new StyleColor(on ? new UnityEngine.Color(0.80f, 0.95f, 0.10f, 1f) : new UnityEngine.Color(0.90f, 0.25f, 0.22f, 1f));
            Round(light, 4f);
            return light;
        }

        /// <summary>
        /// A button lit under the pointer and darker while pressed, as the game's own are: its
        /// colour as it stands when the pointer comes, put back when it goes.
        /// </summary>
        private static void Lively(VisualElement button)
        {
            UnityEngine.Color rest = default;
            bool over = false;
            void Paint(float towardsWhite, float towardsBlack)
            {
                var c = UnityEngine.Color.Lerp(UnityEngine.Color.Lerp(rest, UnityEngine.Color.white, towardsWhite), UnityEngine.Color.black, towardsBlack);
                c.a = rest.a;
                button.style.backgroundColor = new StyleColor(c);
            }
            try
            {
                button.RegisterCallback<PointerEnterEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerEnterEvent>>(
                    new Action<PointerEnterEvent>(_ =>
                    {
                        if (!over) rest = button.resolvedStyle.backgroundColor;
                        over = true;
                        Paint(0.22f, 0f);
                    })), TrickleDown.NoTrickleDown);
                button.RegisterCallback<PointerLeaveEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerLeaveEvent>>(
                    new Action<PointerLeaveEvent>(_ =>
                    {
                        if (over) button.style.backgroundColor = new StyleColor(rest);
                        over = false;
                    })), TrickleDown.NoTrickleDown);
                button.RegisterCallback<PointerDownEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerDownEvent>>(
                    new Action<PointerDownEvent>(_ => { if (over) Paint(0f, 0.18f); })), TrickleDown.TrickleDown);
                button.RegisterCallback<PointerUpEvent>(DelegateSupport.ConvertDelegate<EventCallback<PointerUpEvent>>(
                    new Action<PointerUpEvent>(_ => { if (over) Paint(0.22f, 0f); })), TrickleDown.TrickleDown);
            }
            catch { }
        }

        /// <summary>The glow behind a portrait: green in the middle, the night's blue on the edges, drawn once.</summary>
        private static UnityEngine.Texture2D Glow()
        {
            if (_glow != null) return _glow;
            const int size = 64;
            var texture = new UnityEngine.Texture2D(size, size);
            var middle = new UnityEngine.Color(0.36f, 0.70f, 0.52f, 1f);
            var edge = new UnityEngine.Color(0.24f, 0.30f, 0.42f, 1f);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - size / 2f) / (size / 2f), dy = (y - size * 0.45f) / (size / 2f);
                    float t = Math.Min(1f, (float)Math.Sqrt(dx * dx * 0.8f + dy * dy));
                    texture.SetPixel(x, y, UnityEngine.Color.Lerp(middle, edge, t * t));
                }
            texture.Apply();
            texture.wrapMode = UnityEngine.TextureWrapMode.Clamp;
            texture.hideFlags = UnityEngine.HideFlags.DontUnloadUnusedAsset;
            return _glow = texture;
        }

        // ─── The client's pieces ─────────────────────────────────────────────────────────

        private static readonly UnityEngine.Color Gold = new UnityEngine.Color(1f, 0.82f, 0.35f, 1f);
        private static readonly UnityEngine.Color Red = new UnityEngine.Color(1f, 0.45f, 0.40f, 1f);

        private static void Round(VisualElement element, float radius)
        {
            element.style.borderTopLeftRadius = element.style.borderTopRightRadius = new StyleLength(radius);
            element.style.borderBottomLeftRadius = element.style.borderBottomRightRadius = new StyleLength(radius);
        }

        private static DofusLabel Label(string text, float size = 14f, bool bold = false)
        {
            var label = new DofusLabel();
            label.text = text;
            label.AddToClassList("textShort_largeRegular");
            label.AddToClassList("textColor_white_white100");
            label.style.fontSize = new StyleLength(size);
            if (bold) label.style.unityFontStyleAndWeight = new StyleEnum<UnityEngine.FontStyle>(UnityEngine.FontStyle.Bold);
            label.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.Normal);
            label.style.marginBottom = new StyleLength(4f);
            return label;
        }

        private static DofusLabel Note(string text)
        {
            var note = Label(text, 12f);
            note.style.color = new StyleColor(new UnityEngine.Color(0.70f, 0.70f, 0.78f, 1f));
            note.style.marginBottom = new StyleLength(0f);
            return note;
        }

        private static VisualElement Button(Il2CppSystem.Action click, string text, bool strong, bool enabled)
        {
            var button = new VisualElement();
            button.style.paddingLeft = button.style.paddingRight = new StyleLength(16f);
            button.style.paddingTop = button.style.paddingBottom = new StyleLength(6f);
            button.style.backgroundColor = new StyleColor(strong
                ? new UnityEngine.Color(0.45f, 0.62f, 0.12f, 1f)
                : new UnityEngine.Color(0.36f, 0.36f, 0.48f, 1f));
            Round(button, 4f);
            var label = Label(text, 12f, true);
            label.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.NoWrap);
            label.style.marginBottom = new StyleLength(0f);
            button.Add(label);
            if (enabled)
            {
                button.AddManipulator(new Clickable(click).Cast<IManipulator>());
                Lively(button);
            }
            else button.style.opacity = new StyleFloat(0.4f);
            return button;
        }

        private static Il2CppSystem.Action Do(Action action)
            => DelegateSupport.ConvertDelegate<Il2CppSystem.Action>(new Action(() =>
            {
                try { action(); }
                catch (Exception ex) { MelonLogger.Warning($"[Heroes Reforged] {ex.Message}"); }
            }));

        private static bool ShortcutPressed()
        {
            try
            {
                var keyboard = UnityEngine.InputSystem.Keyboard.current;
                return keyboard != null && keyboard.tabKey.wasPressedThisFrame
                       && (keyboard.leftCtrlKey.isPressed || keyboard.rightCtrlKey.isPressed);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Tab alone, neither Ctrl -- the window's -- nor Shift nor Alt held with it.</summary>
        private static bool NextPressed()
        {
            try
            {
                var keyboard = UnityEngine.InputSystem.Keyboard.current;
                return keyboard != null && keyboard.tabKey.wasPressedThisFrame
                       && !keyboard.ctrlKey.isPressed && !keyboard.shiftKey.isPressed && !keyboard.altKey.isPressed;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Whether a text field has the keyboard -- the chat, a search --: Tab is its own there.</summary>
        private static bool Typing()
        {
            try
            {
                var documents = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIDocument>());
                for (int i = 0; i < documents.Length; i++)
                {
                    var focused = documents[i]?.TryCast<UIDocument>()?.rootVisualElement?.panel?.focusController?.focusedElement;
                    if (focused == null) continue;
                    string type = focused.GetIl2CppType().Name;
                    if (type.Contains("Text") || type.Contains("Input")) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>The layer the client opens its own windows on (RootHigh), else the top document's root.</summary>
        private static VisualElement FindLayer()
        {
            VisualElement high = null, topRoot = null;
            float topOrder = float.MinValue;
            var documents = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIDocument>());
            for (int i = 0; i < documents.Length; i++)
            {
                var document = documents[i]?.TryCast<UIDocument>();
                var root = document?.rootVisualElement;
                if (root == null) continue;
                if (high == null)
                {
                    var named = UQueryExtensions.Q(root, "RootHigh", (string)null);
                    if (named != null && named.panel != null) high = named;
                }
                float width = root.resolvedStyle.width;
                if (!float.IsNaN(width) && width > 0 && document.sortingOrder >= topOrder)
                {
                    topOrder = document.sortingOrder;
                    topRoot = root;
                }
            }
            return high ?? topRoot;
        }

        private static void KeepEvents(VisualElement window)
        {
            try { window.RegisterCallback<PointerDownEvent>(Stop<PointerDownEvent>(), TrickleDown.NoTrickleDown); } catch { }
            try { window.RegisterCallback<PointerUpEvent>(Stop<PointerUpEvent>(), TrickleDown.NoTrickleDown); } catch { }
            try { window.RegisterCallback<MouseDownEvent>(Stop<MouseDownEvent>(), TrickleDown.NoTrickleDown); } catch { }
            try { window.RegisterCallback<MouseUpEvent>(Stop<MouseUpEvent>(), TrickleDown.NoTrickleDown); } catch { }
            try { window.RegisterCallback<ClickEvent>(Stop<ClickEvent>(), TrickleDown.NoTrickleDown); } catch { }
            try { window.RegisterCallback<WheelEvent>(Stop<WheelEvent>(), TrickleDown.NoTrickleDown); } catch { }
        }

        private static EventCallback<T> Stop<T>() where T : EventBase<T>, new()
            => DelegateSupport.ConvertDelegate<EventCallback<T>>(new Action<T>(e =>
            {
                try { e.StopPropagation(); } catch { }
            }));

        // ─── The mouse is the window's ───────────────────────────────────────────────────

        private static bool _guardInstalled;

        /// <summary>Whether the pointer is on the window or on the group panel this frame.</summary>
        public static bool PointerOver => Over(_window) || Over(_panel) || Over(_sheet) || Over(_alert);

        private static bool Over(VisualElement element)
        {
            if (element == null) return false;
            try
            {
                var mouse = UnityEngine.InputSystem.Mouse.current;
                var panel = element.panel;
                if (mouse == null || panel == null) return false;
                var at = mouse.position.ReadValue();
                var onPanel = RuntimePanelUtils.ScreenToPanel(panel, new UnityEngine.Vector2(at.x, UnityEngine.Screen.height - at.y));
                return element.worldBound.Contains(onPanel);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// A click on the window is not a click on the map: while the pointer is on it the game's
        /// InputUtility says «over the interface» and reports no button, as Headhunters does.
        /// </summary>
        private static void InstallInputGuard()
        {
            if (_guardInstalled) return;
            _guardInstalled = true;
            var harmony = new HarmonyLib.Harmony("jondo.heroesreforged.input");
            var overUi = new HarmonyLib.HarmonyMethod(typeof(HeroesReforgedClientMod).GetMethod(nameof(SayOverUi)));
            var noButton = new HarmonyLib.HarmonyMethod(typeof(HeroesReforgedClientMod).GetMethod(nameof(SayNoButton)));
            var type = typeof(Il2CppAnkama.Utilities.InputUtility);
            int applied = 0;
            int total = 0;
            void Patch(string name, HarmonyLib.HarmonyMethod postfix)
            {
                total++;
                try
                {
                    var method = HarmonyLib.AccessTools.Method(type, name);
                    if (method == null)
                    {
                        MelonLogger.Warning($"[Heroes Reforged] InputUtility.{name} not found (not guarded).");
                        return;
                    }
                    harmony.Patch(method, postfix: postfix);
                    applied++;
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[Heroes Reforged] InputUtility.{name} not guarded: {ex.Message}");
                }
            }
            Patch("get_isPointerOverUI", overUi);
            foreach (string name in new[] { "GetPointerDown", "IsPointerDown", "GetPointerUp", "GetSecondaryDown", "IsSecondaryDown",
                                            "GetSecondaryUp", "GetTertiaryDown", "IsTertiaryDown", "GetTertiaryUp" })
                Patch(name, noButton);
            MelonLogger.Msg($"[Heroes Reforged] InputUtility guard installed: {applied}/{total} Harmony patches applied.");
        }

        // ─── Escape is the window's ──────────────────────────────────────────────────────

        /// <summary>An Escape the windows took this frame, for <see cref="OnUpdate"/> to close the top one.</summary>
        private static volatile bool _escapePressed;

        /// <summary>Whether Escape was down in the keyboard's last event: a press is its going down.</summary>
        private static bool _escapeDown;

        /// <summary>Whether one of the mod's windows is open, for Escape to close it.</summary>
        private static bool AnyWindowOpen => _window != null || _sheet != null || _alert != null;

        /// <summary>
        /// Escape closes the mod's window on top, as it closes the game's own (dagostin, 2026-11-21).
        /// The windows are none of the game's: Escape went past them to the game, which opened its
        /// pause menu over them and left them open whatever was pressed. While one is open the
        /// keyboard's events that hold Escape down are taken out of the Input System before the game
        /// reads them (InputEventPtr.handled), and the mod closes its window itself. Measured with
        /// the MCP's client on 2026-11-21: Escape opened the pause menu over the window, now it closes it.
        /// </summary>
        private static Action<UnityEngine.InputSystem.LowLevel.InputEventPtr, UnityEngine.InputSystem.InputDevice> _escapeManagedCallback;
        private static Il2CppSystem.Action<UnityEngine.InputSystem.LowLevel.InputEventPtr, UnityEngine.InputSystem.InputDevice> _escapeListener;

        private static void InstallEscapeGuard()
        {
            try
            {
                _escapeManagedCallback = OnInputEvent;
                _escapeListener = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<UnityEngine.InputSystem.LowLevel.InputEventPtr, UnityEngine.InputSystem.InputDevice>>(
                    _escapeManagedCallback);
                UnityEngine.InputSystem.InputSystem.onEvent += _escapeListener;
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[Heroes Reforged] Escape not guarded: {ex.Message}");
            }
        }

        private static readonly int StateEvent = FourCC("STAT"), KeyboardState = FourCC("KEYS");

        private static int FourCC(string s) => (s[0] << 24) | (s[1] << 16) | (s[2] << 8) | s[3];

        /// <summary>
        /// One of the Input System's events: a keyboard's state with Escape down is the windows'.
        /// </summary>
        /// <remarks>
        /// What the converted delegate is handed is not the InputEventPtr but where it is kept: read
        /// as it came, the event's type was garbage («must be a StateEvent ... but is a 0"}d»), and
        /// once dereferenced it is the «STAT» the keyboard sent. The event is read raw, as JondoFix's
        /// TestInput writes it: the header, «KEYS» at 20 and one bit a key from 24; «handled» is the
        /// high bit of the event's id at 16 (InputEvent.kHandledMask), which keeps it from the game.
        /// </remarks>
        private static unsafe void OnInputEvent(UnityEngine.InputSystem.LowLevel.InputEventPtr input, UnityEngine.InputSystem.InputDevice device)
        {
            try
            {
                var keyboard = UnityEngine.InputSystem.Keyboard.current;
                if (keyboard == null || device == null || device.deviceId != keyboard.deviceId) return;
                IntPtr held = (IntPtr)input.ToPointer();
                if (held == IntPtr.Zero) return;
                IntPtr e = Marshal.ReadIntPtr(held);
                if (e == IntPtr.Zero || Marshal.ReadInt32(e) != StateEvent || Marshal.ReadInt32(e, 20) != KeyboardState) return;
                int key = (int)UnityEngine.InputSystem.Key.Escape;
                bool down = (Marshal.ReadByte(e, 24 + key / 8) & (1 << (key % 8))) != 0;
                bool pressed = down && !_escapeDown;
                _escapeDown = down;
                if (!down || !AnyWindowOpen) return;
                Marshal.WriteInt32(e, 16, Marshal.ReadInt32(e, 16) | unchecked((int)0x80000000));
                if (pressed) _escapePressed = true;
            }
            catch { }
        }

        /// <summary>The mod's window on top closed: the creation screen, a hero's sheet, the quest alert, the window.</summary>
        private static void CloseTopmost()
        {
            if (_sheet != null) CloseSheet();
            else if (_alert != null) CloseQuestAlert();
            else if (_window != null) Close();
        }

        public static void SayOverUi(ref bool __result)
        {
            if (PointerOver) __result = true;
        }

        public static void SayNoButton(ref bool __result)
        {
            if (PointerOver) __result = false;
        }
    }
}
