// Code Obfuscator — readable aliases (v5.1).
//
// The random generator turns ShopPanel into NovaLoader. That is the point for code nobody looks at again, but a name
// that is SENT somewhere comes back: a Firebase report that says screen = "NovaLoader" tells its owner nothing.
// Names on the analytics surface (see ObfAnalytics) and sensitive names therefore get an alias built from the
// original, word by word, that keeps the meaning and drops the wording:
//     level_complete -> stage_finish      ShopPanel -> StoreBoard      coins_spent -> credits_used
//   • a word in the vocabulary becomes its synonym (every synonym belongs to exactly one word, so two different
//     names stay different), inflections included (coins / opened / loading);
//   • any other word loses its later vowels (permission -> permssn), which its author still recognises;
//   • brand terms are dropped; separators, casing, digits and prefixes (_x, m_X, X_Y) are kept.
// Because it works per word, "level_" + n + "_complete" and "level_3_complete" come out consistent.
//
// Aliases are a pure function of the name + vocabulary, and every alias that was applied is also remembered in
// ProjectSettings/CodeObfuscator.aliases.json, so the next build reports the SAME names. Commit that file.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace CodeObfuscator
{
    /// Which names get a readable alias instead of a random one.
    public enum ObfReadableScope { Off = 0, Analytics = 1, AnalyticsAndSensitive = 2, Everything = 3 }

    public class ObfReadable
    {
        // word -> synonym. Left sides are unique by construction, right sides must be too (checked in the constructor).
        const string k_Words = @"
level stage|stage phase|phase period|world realm|chapter section|episode series|round lap|turn shift|match bout|game play|play engage|session visit
start launch|begin commence|end close|close dismiss|complete finish|completion finishing|finish conclude|win victory|won triumphed|winning victorious|winner victor|lose defeat|lost beaten|defeat vanquish|fail miss|failure misfire
retry reattempt|restart reboot|resume recommence|pause halt|quit abandon|leave depart|exit egress|skip bypass|continue proceed|next following|previous prior|prev earlier|open enter|show display|shown displayed|view observe|watch monitor|hide conceal|hidden concealed|click tap|tap touch|press push|select pick|choose elect|chosen elected
load fetch|save stash|update refresh|create produce|remove discard|delete erase|add gain|get obtain|set assign|check probe|init prime|send dispatch|sent dispatched|receive accept|collect gather|spend use|spent used|earn attain|give grant|given granted|take grab|taken grabbed|find locate|found located|try trial|attempt effort
track follow|log note|report brief|event signal|analytics stats|telemetry readings|firebase cloudlog|crashlytics faultlog|parameter argument|param arg|property trait
player gamer|user member|enemy rival|boss chief|hero lead|character figure|friend buddy|team squad|guild clan
shop store|store outlet|panel board|popup dialog|dialog prompt|screen page|page sheet|window pane|menu nav|button btn|tab strip|banner ribbon|icon glyph|text caption|label tag
manager hub|controller driver|handler agent|service provider|provider origin|system engine|helper aide|util toolbox|utility toolset|factory maker|router navigator|wallet purse|inventory backpack|item piece|data info|info detail|config settings|setting option|state condition|status standing|mode variant|type kind|name title|count tally|total overall|number num|amount qty|index pos|time timing|duration span|timer ticker|result outcome|error fault|reason cause|source via|placement spot|position place|network grid|device handset|version edition|language locale|country region|difficulty grade|score points|rank position|leaderboard ranking|achievement trophy|booster powerup|power might|boost lift|life heart|lives hearts|energy stamina|star badge|chest crate|box carton|step move|tutorial guide|onboarding intro|quest errand|mission task|task job|daily everyday|weekly sevenday|challenge contest|tournament cup|pack parcel|bundle combo|map chart|weapon gear|skill talent|upgrade improve|unlock release|speed pace|health vitality|damage harm|kill takedown|spawn appear|video clip|sound audio|music tune|notification alert|message msg|rating review|share relay|invite summon|home lobby|summary recap
coin credit|gem crystal|diamond jewel|gold bullion|cash funds|money capital|currency tender|balance reserve|price cost|purchase order|buy acquire|bought acquired|sell trade|sold traded|iap storebuy|payment settlement|pay settle|paid settled|billing invoicing|receipt slip|refund giveback|discount markdown|offer deal|sku article|subscription membership|subscribe enrol|premium elite|vip patron|revenue income|ecpm yield
ad promo|admob promonet|interstitial fullpromo|rewarded bonus|reward prize
cheat tamper|hack breach|secret veiled|token pass|password phrase|passcode digits|credential proof|auth verify|login signin|logout signout|encrypt seal|decrypt unseal|cipher codec|license permit|security safety|secure safe|email mailbox|phone dial";

        // Words that mark an identifier as sensitive: economy, purchases, ads, accounts, anti-cheat, telemetry.
        const string k_Sensitive = "coin gem diamond gold cash money currency wallet balance price purchase buy bought iap payment pay billing receipt refund discount offer sku "
            + "subscription subscribe premium vip revenue ecpm ad ads admob interstitial rewarded reward cheat hack anticheat secret token password passcode credential auth login "
            + "encrypt decrypt cipher license security secure email phone analytics telemetry firebase crashlytics apikey noads secretkey userid";

        /// Names Firebase / GA4 defines itself. They feed built-in reports, LTV / ROAS and Google Ads, and are public knowledge.
        static readonly HashSet<string> StandardEvents = Set("ad_impression add_payment_info add_shipping_info add_to_cart add_to_wishlist app_open begin_checkout campaign_details "
            + "earn_virtual_currency generate_lead in_app_purchase join_group level_end level_start level_up login post_score purchase refund remove_from_cart screen_view search select_content "
            + "select_item select_promotion share sign_up spend_virtual_currency tutorial_begin tutorial_complete unlock_achievement view_cart view_item view_item_list view_promotion view_search_results "
            + "ad_click ad_exposure ad_query ad_reward adunit_exposure app_clear_data app_exception app_remove app_store_refund app_update error first_open first_visit os_update session_start user_engagement "
            + "notification_dismiss notification_foreground notification_open notification_receive");
        static readonly HashSet<string> StandardParams = Set("achievement_id ad_format aclid ad_platform ad_source ad_unit_name affiliation cp1 campaign campaign_id character content content_type coupon "
            + "creative_format creative_name creative_slot currency destination discount end_date extend_session flight_number free_trial group_id index item_brand item_category item_category2 item_category3 "
            + "item_category4 item_category5 item_id item_list_id item_list_name item_name item_variant items level level_name location location_id marketing_tactic medium method number_of_nights "
            + "number_of_passengers number_of_rooms origin payment_type price price_is_discounted product_id product_name promotion_id promotion_name quantity score screen_class screen_name search_term "
            + "shipping shipping_tier source source_platform start_date subscription success tax term transaction_id travel_class value virtual_currency_name");
        // ---- Google AdMob, spelled exactly as in Google's docs — these are never renamed, not even by hand ----
        // events + parameters: support.google.com/firebase/answer/9234069, firebase.google.com/docs/analytics/measure-ad-revenue
        // response extras:     developers.google.com/admob/unity/impression-level-ad-revenue
        static readonly HashSet<string> AdMobEvents = Set("ad_click ad_exposure ad_impression ad_query ad_reward adunit_exposure");
        static readonly HashSet<string> AdMobParams = Set("ad_platform ad_source ad_unit_name ad_format value currency ad_event_id ad_unit_code reward_type reward_value exposure_time "
            + "mediation_group_name mediation_ab_test_name mediation_ab_test_variant");
        /// C# names of the Google Mobile Ads Unity plugin: kept even when the plugin itself is not found in the project.
        public static readonly HashSet<string> AdMobApi = Set("OnAdPaid OnAdImpressionRecorded OnAdClicked OnAdFullScreenContentOpened OnAdFullScreenContentClosed OnAdFullScreenContentFailed "
            + "OnBannerAdLoaded OnBannerAdLoadFailed HandleAdPaidEvent AppStateChanged AppStateEventNotifier AppStateEventClient MobileAds RewardedAd InterstitialAd RewardedInterstitialAd AppOpenAd BannerView "
            + "AdRequest AdError LoadAdError AdValue CurrencyCode Precision PrecisionType PublisherProvided Estimated Precise AdSize AdPosition ResponseInfo AdapterResponseInfo AdSourceId AdSourceName "
            + "AdSourceInstanceId AdSourceInstanceName AdapterClassName LatencyMillis AdUnitMapping GetResponseId GetLoadedAdapterResponseInfo GetResponseExtras CanShowAd InitializationStatus "
            + "ServerSideVerificationOptions SetServerSideVerificationOptions RaiseAdEventsOnUnityMainThread");
        /// Ad formats, when an enum value is sent as ad_format.
        public static readonly HashSet<string> AdFormats = Set("Banner Interstitial Rewarded RewardedInterstitial AppOpen Native");

        /// True for a name the AdMob docs define, and for a piece one of them can be put together from ("ad_" + kind).
        public static bool IsAdMob(string name, ObfNameRole role, bool fragment)
        {
            var set = role == ObfNameRole.Event ? AdMobEvents : AdMobParams;
            return set.Contains(name) || (fragment && name.Length > 2 && set.Any(x => x.StartsWith(name, StringComparison.Ordinal) || x.EndsWith(name[0] == '_' ? name : "_" + name, StringComparison.Ordinal)));
        }

        static readonly HashSet<string> StandardProps = Set("allow_personalized_ads sign_up_method");

        static HashSet<string> Set(string s) => new HashSet<string>(s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

        public const int EventLimit = 40, PropertyLimit = 24;

        readonly Dictionary<string, string> _words = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly HashSet<string> _sensitive = Set(k_Sensitive);
        readonly List<string> _brand;
        readonly Dictionary<string, string> _ledger;
        /// Vocabulary problems worth telling the user about (two words sharing one synonym).
        public readonly List<string> problems = new List<string>();

        public ObfReadable(ObfSettings s, List<string> brandTerms)
        {
            _brand = brandTerms ?? new List<string>();
            _ledger = s?.aliasLedger ?? new Dictionary<string, string>();
            foreach (var pair in k_Words.Split(new[] { '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int sp = pair.IndexOf(' '); if (sp > 0) _words[pair.Substring(0, sp)] = pair.Substring(sp + 1).Trim();
            }
            foreach (var line in s?.aliasWords ?? new string[0])
            {
                var m = Regex.Match(line, @"^([A-Za-z]+)\s*(?:=>|->|=)\s*([A-Za-z][A-Za-z0-9]*)$");
                if (m.Success) _words[m.Groups[1].Value.ToLowerInvariant()] = m.Groups[2].Value.ToLowerInvariant();
                else problems.Add("unparsed word alias (use coin => credit): " + line);
            }
            foreach (var g in _words.GroupBy(kv => kv.Value).Where(g => g.Count() > 1))
                problems.Add("words " + string.Join(", ", g.Select(kv => kv.Key)) + " share the alias '" + g.Key + "' — names that differ only in them get a suffix");
            foreach (var w in s?.sensitiveWords ?? new string[0]) _sensitive.Add(w.Trim().ToLowerInvariant());
        }

        // ------------------------------------------------------------------------------------------
        static readonly Regex TokenRe = new Regex(@"\{[^{}]*\}|[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+|[^A-Za-z0-9]", RegexOptions.Compiled);

        /// The alias of a name, or null when nothing readable is left of it (a pure brand word).
        public string Alias(string old)
        {
            if (string.IsNullOrEmpty(old)) return null;
            string s = old;
            foreach (var t in _brand)
            {
                int at;
                while (t.Length > 0 && (at = s.IndexOf(t, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    int end = at + t.Length;
                    if (end < s.Length && (s[end] == '_' || s[end] == '-' || s[end] == ' ')) end++;   // "orion_session" -> "session"
                    s = s.Substring(0, at) + s.Substring(end);
                }
            }
            bool mixed = s.Any(char.IsLower);
            var sb = new StringBuilder(s.Length + 8);
            foreach (Match m in TokenRe.Matches(s))
            {
                string w = m.Value;
                if (w.Length < 2 || !char.IsLetter(w[0])) { sb.Append(w); continue; }
                string a = Word(w.ToLowerInvariant());
                if (!char.IsUpper(w[0])) sb.Append(a);
                else if (char.IsUpper(w[1]) && !mixed) sb.Append(a.ToUpperInvariant());
                else sb.Append(char.ToUpperInvariant(a[0])).Append(a, 1, a.Length - 1);
            }
            string r = sb.ToString();
            if (!r.Any(char.IsLetter) || ObfBrand.FirstTermIn(r, _brand) != null) return null;
            return char.IsDigit(r[0]) ? null : r;
        }

        string Word(string w)
        {
            if (_words.TryGetValue(w, out var a)) return a;
            // inflections of a known word: coins, boxes, entries / opened, completed, tapped / loading, winning
            if (w.EndsWith("s") && Stem(w, new[] { "s", "es" }, "ies", out a)) return a + (a.EndsWith("s") || a.EndsWith("x") || a.EndsWith("sh") || a.EndsWith("ch") ? "es" : "s");
            if (w.EndsWith("ed") && Stem(w, new[] { "ed", "d" }, "ied", out a)) return a.EndsWith("e") ? a + "d" : a.EndsWith("y") && !Vowel(a[Math.Max(0, a.Length - 2)]) ? a.Substring(0, a.Length - 1) + "ied" : a + "ed";
            if (w.EndsWith("ing") && Stem(w, new[] { "ing" }, null, out a)) return (a.EndsWith("e") && !a.EndsWith("ee") ? a.Substring(0, a.Length - 1) : a) + "ing";
            return Skeleton(w);
        }

        bool Stem(string w, string[] suffixes, string ySuffix, out string alias)
        {
            foreach (var suf in suffixes)
            {
                if (!w.EndsWith(suf) || w.Length - suf.Length < 2) continue;
                string st = w.Substring(0, w.Length - suf.Length);
                if (_words.TryGetValue(st, out alias)) return true;
                if (suf != "s" && _words.TryGetValue(st + "e", out alias)) return true;
                if (suf != "s" && st.Length > 3 && st[st.Length - 1] == st[st.Length - 2] && _words.TryGetValue(st.Substring(0, st.Length - 1), out alias)) return true;
            }
            alias = null;
            return ySuffix != null && w.EndsWith(ySuffix) && _words.TryGetValue(w.Substring(0, w.Length - ySuffix.Length) + "y", out alias);
        }

        static bool Vowel(char c) => c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u';

        /// permission -> permssn, routed -> routd. The first vowel stays: "rtd" would be as useless in a report as a random name.
        static string Skeleton(string w)
        {
            if (w.Length < 5) return w;
            int keep = 0; while (keep < w.Length && !Vowel(w[keep])) keep++;      // up to and including the first vowel (group)
            while (keep < w.Length && Vowel(w[keep])) keep++;
            if (keep < 2) keep = 2;
            if (keep >= w.Length) return w;
            var sb = new StringBuilder(w.Substring(0, keep));
            for (int i = keep; i < w.Length; i++) if (!Vowel(w[i])) sb.Append(w[i]);
            return sb.ToString();
        }

        // ------------------------------------------------------------------------------------------
        /// True when any word of the identifier (or two neighbouring words: apiKey, noAds) is a sensitive one.
        public bool IsSensitive(string id)
        {
            string prev = null;
            foreach (Match m in TokenRe.Matches(id))
            {
                if (!char.IsLetter(m.Value[0])) { if (m.Value != "_") prev = null; continue; }
                string w = m.Value.ToLowerInvariant();
                if (_sensitive.Contains(w) || (w.Length > 3 && w.EndsWith("s") && _sensitive.Contains(w.Substring(0, w.Length - 1)))) return true;
                if (prev != null && _sensitive.Contains(prev + w)) return true;
                prev = w;
            }
            return false;
        }

        /// A name the analytics backend itself defines: renaming it would silently break built-in reports.
        public static bool IsStandard(string name, ObfNameRole role)
        {
            string n = name.ToLowerInvariant();
            if (n.StartsWith("firebase_") || n.StartsWith("google_") || n.StartsWith("ga_") || n.StartsWith("af_") || n.StartsWith("fb_")) return true;
            if (IsAdMob(n, role, false)) return true;
            return role == ObfNameRole.Event ? StandardEvents.Contains(n) : role == ObfNameRole.UserProperty ? StandardProps.Contains(n) : StandardParams.Contains(n);
        }

        // ---------------- strings sent to analytics ----------------
        readonly Dictionary<string, string> _strings = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly HashSet<string> _stringTargets = new HashSet<string>(StringComparer.Ordinal);

        /// Alias of an event / parameter / property name. taken = every name the project sends, so an alias never equals another real name.
        /// A fragment ("level_" of "level_" + n) is never suffixed: it must stay consistent with the whole name.
        public string ForString(string old, ObfNameRole role, bool fragment, ICollection<string> taken)
        {
            if (_strings.TryGetValue(old, out var done)) return done;
            int limit = role == ObfNameRole.UserProperty ? PropertyLimit : EventLimit;
            if (_ledger.TryGetValue("str:" + old, out var a) && ObfBrand.FirstTermIn(a, _brand) == null && (fragment || !_stringTargets.Contains(a))) { }
            else
            {
                string b = Alias(old) ?? "app_" + (old.Length % 10);
                if (b == old && !fragment) b = old + (old.Contains("_") ? "_x" : old.Any(char.IsLower) ? "X" : "_X");
                if (b.Length > limit) b = b.Substring(0, limit - 3).TrimEnd('_') + "_" + (Hash(old) % 90 + 10);
                a = b;
                if (!fragment)
                    for (char c = 'b'; (_stringTargets.Contains(a) || taken.Contains(a) || IsStandard(a, role)) && c <= 'z'; c++)
                        a = (b.Length > limit - 2 ? b.Substring(0, limit - 2) : b) + "_" + c;
            }
            _strings[old] = a;
            _stringTargets.Add(a);
            return a;
        }

        static int Hash(string s) { unchecked { int h = 17; foreach (char c in s) h = h * 31 + c; return h & 0x7fffffff; } }

        // ---------------- identifiers / object names / asset names ----------------
        /// Candidates in order of preference; the generator takes the first free one.
        public IEnumerable<string> Candidates(string ledgerKey, string old, bool identifier)
        {
            if (_ledger.TryGetValue(ledgerKey, out var known) && ObfBrand.FirstTermIn(known, _brand) == null) yield return known;
            string a = Alias(old);
            if (a == null) yield break;
            if (identifier) { if (!ObfCSharpText.IsIdentifier(a)) yield break; }
            else
            {
                a = Regex.Replace(a, @"[^A-Za-z0-9 _\-().]", " ").Trim(' ', '-', '.');
                if (a.Length == 0 || !char.IsLetter(a[0])) yield break;
            }
            if (a != old) yield return a;
            bool snake = a.TrimStart('_').Contains("_"), upper = !a.Any(char.IsLower);
            for (char c = 'B'; c <= 'Z'; c++) yield return a + (snake ? "_" : "") + (snake && !upper ? char.ToLowerInvariant(c) : c);
            for (int n = 2; n < 200; n++) yield return a + "_" + n;
        }
    }

    /// Aliases already used in an earlier build: ProjectSettings/CodeObfuscator.aliases.json.
    /// Editor-only and never part of a build, but it maps aliases back to the real names — keep it as private as the source.
    [Serializable]
    public class ObfAliasLedger
    {
        [Serializable] public class Item { public string key, alias; }
        public List<Item> items = new List<Item>();

        public static string Path => System.IO.Path.Combine(ObfProfile.ProjectRoot, "ProjectSettings", "CodeObfuscator.aliases.json").Replace('\\', '/');

        public static Dictionary<string, string> Load()
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(Path))
                    foreach (var i in JsonUtility.FromJson<ObfAliasLedger>(File.ReadAllText(Path))?.items ?? new List<Item>())
                        if (!string.IsNullOrEmpty(i.key) && !string.IsNullOrEmpty(i.alias)) d[i.key] = i.alias;
            }
            catch (Exception ex) { Debug.LogWarning("[CodeObfuscator] could not read " + Path + ": " + ex.Message); }
            return d;
        }

        /// Adds this run's aliases to the ones already known. Names that are gone from the code stay: an old build may still report them.
        public static void Merge(Dictionary<string, string> used)
        {
            var all = Load();
            foreach (var kv in used) all[kv.Key] = kv.Value;
            var l = new ObfAliasLedger { items = all.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => new Item { key = k.Key, alias = k.Value }).ToList() };
            File.WriteAllText(Path, JsonUtility.ToJson(l, true));
        }
    }
}
