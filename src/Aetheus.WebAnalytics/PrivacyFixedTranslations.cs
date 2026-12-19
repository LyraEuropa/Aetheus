// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.WebAnalytics;

/// <summary>The statements the package fixes for every site: purpose, legal basis and the retention of
/// the technical telemetry. They are no longer options. Same 24 official EU languages as
/// <see cref="PrivacyTranslations"/>.</summary>
internal sealed record PrivacyFixedText(string Purpose, string LegalBasis, string TelemetryRetention);

internal static class PrivacyFixedTranslations
{
    // The retention sentence states AetheusWebAnalyticsDefaults.TelemetryRetentionMonths (13) months.
    private static readonly IReadOnlyDictionary<string, PrivacyFixedText> Texts =
        new Dictionary<string, PrivacyFixedText>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = new("Audience statistics of this site only.", "Legitimate interest (Article 6(1)(f) GDPR).", "Up to 13 months"),
            ["fr"] = new("Statistiques d’audience de ce site uniquement.", "Intérêt légitime (article 6, paragraphe 1, point f, du RGPD).", "Jusqu’à 13 mois"),
            ["nl"] = new("Uitsluitend publieksstatistieken van deze site.", "Gerechtvaardigd belang (artikel 6, lid 1, punt f, AVG).", "Maximaal 13 maanden"),
            ["de"] = new("Ausschließlich Reichweitenstatistiken dieser Website.", "Berechtigtes Interesse (Art. 6 Abs. 1 Buchst. f DSGVO).", "Bis zu 13 Monate"),
            ["es"] = new("Estadísticas de audiencia de este sitio únicamente.", "Interés legítimo (artículo 6, apartado 1, letra f, del RGPD).", "Hasta 13 meses"),
            ["it"] = new("Solo statistiche di audience di questo sito.", "Legittimo interesse (articolo 6, paragrafo 1, lettera f, del GDPR).", "Fino a 13 mesi"),
            ["pt"] = new("Apenas estatísticas de audiência deste sítio.", "Interesse legítimo (artigo 6.º, n.º 1, alínea f), do RGPD).", "Até 13 meses"),
            ["pl"] = new("Wyłącznie statystyki oglądalności tej witryny.", "Prawnie uzasadniony interes (art. 6 ust. 1 lit. f RODO).", "Do 13 miesięcy"),
            ["cs"] = new("Pouze statistiky návštěvnosti tohoto webu.", "Oprávněný zájem (čl. 6 odst. 1 písm. f) GDPR).", "Až 13 měsíců"),
            ["sk"] = new("Iba štatistiky návštevnosti tohto webu.", "Oprávnený záujem (čl. 6 ods. 1 písm. f) GDPR).", "Až 13 mesiacov"),
            ["sl"] = new("Samo statistika obiskanosti tega spletnega mesta.", "Zakoniti interes (člen 6(1)(f) Splošne uredbe o varstvu podatkov).", "Do 13 mesecev"),
            ["hr"] = new("Samo statistika posjećenosti ove web-stranice.", "Legitimni interes (članak 6. stavak 1. točka (f) GDPR-a).", "Do 13 mjeseci"),
            ["hu"] = new("Kizárólag e webhely látogatottsági statisztikái.", "Jogos érdek (GDPR 6. cikk (1) bekezdés f) pont).", "Legfeljebb 13 hónap"),
            ["ro"] = new("Exclusiv statistici de audiență ale acestui site.", "Interes legitim (articolul 6 alineatul (1) litera (f) din RGPD).", "Până la 13 luni"),
            ["bg"] = new("Само статистика за посещаемостта на този сайт.", "Законен интерес (член 6, параграф 1, буква е) от ОРЗД).", "До 13 месеца"),
            ["el"] = new("Μόνο στατιστικά στοιχεία επισκεψιμότητας αυτού του ιστότοπου.", "Έννομο συμφέρον (άρθρο 6 παρ. 1 στοιχ. στ) ΓΚΠΔ).", "Έως 13 μήνες"),
            ["da"] = new("Udelukkende besøgsstatistik for dette websted.", "Legitim interesse (artikel 6, stk. 1, litra f, i GDPR).", "Op til 13 måneder"),
            ["sv"] = new("Enbart besöksstatistik för denna webbplats.", "Berättigat intresse (artikel 6.1 f i GDPR).", "Upp till 13 månader"),
            ["fi"] = new("Vain tämän sivuston kävijätilastot.", "Oikeutettu etu (yleisen tietosuoja-asetuksen 6 artiklan 1 kohdan f alakohta).", "Enintään 13 kuukautta"),
            ["et"] = new("Ainult selle saidi külastatavuse statistika.", "Õigustatud huvi (isikuandmete kaitse üldmääruse artikli 6 lõike 1 punkt f).", "Kuni 13 kuud"),
            ["lv"] = new("Tikai šīs vietnes apmeklējuma statistika.", "Leģitīmās intereses (VDAR 6. panta 1. punkta f) apakšpunkts).", "Līdz 13 mēnešiem"),
            ["lt"] = new("Tik šios svetainės lankomumo statistika.", "Teisėtas interesas (BDAR 6 straipsnio 1 dalies f punktas).", "Iki 13 mėnesių"),
            ["ga"] = new("Staitisticí lucht féachana an láithreáin seo amháin.", "Leas dlisteanach (Airteagal 6(1)(f) den GDPR).", "Suas le 13 mhí"),
            // Maltese (mt): machine-written, needs a review by a native speaker (like the other tables).
            ["mt"] = new("Statistika tal-udjenza ta’ dan is-sit biss.", "Interess leġittimu (l-Artikolu 6(1)(f) tal-GDPR).", "Sa 13-il xahar")
        };

    public static PrivacyFixedText Current => Texts[PrivacyTranslations.CurrentLanguage];

    internal static IEnumerable<string> SupportedLanguages => Texts.Keys;
}
