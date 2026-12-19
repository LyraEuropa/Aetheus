// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.WebAnalytics;

internal sealed record PrivacyText(string Title, string Intro, string NoStorage, string Details, string OptOut, string Confirmed);
internal sealed record TelemetryText(string Title, string Intro, string Retention);
internal sealed record PrivacyLabels(
    string Controller,
    string Contact,
    string Purpose,
    string LegalBasis,
    string Hosting,
    string DetailedRetention,
    string SessionRetention,
    string AnonymousAggregates,
    string NoticeVersion);

internal static class PrivacyTranslations
{
    private static readonly IReadOnlyDictionary<string, PrivacyText> Texts =
        new Dictionary<string, PrivacyText>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = new("Audience measurement", "We measure visits to improve this service.", "No analytical cookie or browser storage is used.", "The measurements are pseudonymous and limited to this application.", "Refuse audience measurement", "Your refusal has been saved."),
            ["fr"] = new("Mesure d’audience", "Nous mesurons les visites pour améliorer ce service.", "Aucun cookie analytique ni stockage navigateur n’est utilisé.", "Les mesures sont pseudonymes et limitées à cette application.", "Refuser la mesure d’audience", "Votre refus a été enregistré."),
            ["nl"] = new("Publieksmeting", "We meten bezoeken om deze dienst te verbeteren.", "Er worden geen analytische cookies of browseropslag gebruikt.", "De metingen zijn pseudoniem en beperkt tot deze toepassing.", "Publieksmeting weigeren", "Uw weigering is opgeslagen."),
            ["de"] = new("Reichweitenmessung", "Wir messen Besuche, um diesen Dienst zu verbessern.", "Es werden keine Analyse-Cookies oder Browser-Speicher verwendet.", "Die Messungen sind pseudonym und auf diese Anwendung beschränkt.", "Reichweitenmessung ablehnen", "Ihre Ablehnung wurde gespeichert."),
            ["es"] = new("Medición de audiencia", "Medimos las visitas para mejorar este servicio.", "No se utilizan cookies analíticas ni almacenamiento del navegador.", "Las mediciones son seudónimas y se limitan a esta aplicación.", "Rechazar la medición", "Su rechazo ha sido guardado."),
            ["it"] = new("Misurazione del pubblico", "Misuriamo le visite per migliorare questo servizio.", "Non vengono usati cookie analitici né memoria del browser.", "Le misurazioni sono pseudonime e limitate a questa applicazione.", "Rifiuta la misurazione", "Il rifiuto è stato salvato."),
            ["pt"] = new("Medição de audiência", "Medimos as visitas para melhorar este serviço.", "Não usamos cookies analíticos nem armazenamento do navegador.", "As medições são pseudónimas e limitadas a esta aplicação.", "Recusar a medição", "A sua recusa foi guardada."),
            ["pl"] = new("Pomiar odbiorców", "Mierzymy wizyty, aby ulepszać tę usługę.", "Nie używamy analitycznych plików cookie ani pamięci przeglądarki.", "Pomiary są pseudonimowe i ograniczone do tej aplikacji.", "Odmów pomiaru", "Twój sprzeciw został zapisany."),
            ["cs"] = new("Měření návštěvnosti", "Měříme návštěvy, abychom tuto službu zlepšili.", "Nepoužíváme analytické cookies ani úložiště prohlížeče.", "Měření jsou pseudonymní a omezená na tuto aplikaci.", "Odmítnout měření", "Vaše odmítnutí bylo uloženo."),
            ["sk"] = new("Meranie návštevnosti", "Meriame návštevy, aby sme túto službu zlepšili.", "Nepoužívame analytické cookies ani úložisko prehliadača.", "Merania sú pseudonymné a obmedzené na túto aplikáciu.", "Odmietnuť meranie", "Vaše odmietnutie bolo uložené."),
            ["sl"] = new("Merjenje obiska", "Obiske merimo za izboljšanje te storitve.", "Ne uporabljamo analitičnih piškotkov ali shrambe brskalnika.", "Meritve so psevdonimne in omejene na to aplikacijo.", "Zavrni merjenje", "Vaša zavrnitev je shranjena."),
            ["hr"] = new("Mjerenje posjećenosti", "Mjerimo posjete kako bismo poboljšali ovu uslugu.", "Ne koristimo analitičke kolačiće ni pohranu preglednika.", "Mjerenja su pseudonimna i ograničena na ovu aplikaciju.", "Odbij mjerenje", "Vaše odbijanje je spremljeno."),
            ["hu"] = new("Látogatottságmérés", "A szolgáltatás javításához mérjük a látogatásokat.", "Nem használunk analitikai sütit vagy böngészőtárhelyet.", "A mérések álnevesek és erre az alkalmazásra korlátozódnak.", "Mérés elutasítása", "Az elutasítást elmentettük."),
            ["ro"] = new("Măsurarea audienței", "Măsurăm vizitele pentru a îmbunătăți acest serviciu.", "Nu folosim cookie-uri analitice sau stocare în browser.", "Măsurătorile sunt pseudonime și limitate la această aplicație.", "Refuză măsurarea", "Refuzul dumneavoastră a fost salvat."),
            ["bg"] = new("Измерване на аудиторията", "Измерваме посещенията, за да подобрим услугата.", "Не използваме аналитични бисквитки или хранилище на браузъра.", "Измерванията са псевдонимни и ограничени до това приложение.", "Отказ от измерване", "Вашият отказ е запазен."),
            ["el"] = new("Μέτρηση κοινού", "Μετράμε τις επισκέψεις για να βελτιώσουμε την υπηρεσία.", "Δεν χρησιμοποιούνται αναλυτικά cookies ή αποθήκευση προγράμματος περιήγησης.", "Οι μετρήσεις είναι ψευδωνυμοποιημένες και περιορίζονται σε αυτή την εφαρμογή.", "Άρνηση μέτρησης", "Η άρνησή σας αποθηκεύτηκε."),
            ["da"] = new("Publikumsmåling", "Vi måler besøg for at forbedre denne tjeneste.", "Der bruges ingen analysecookies eller browserlager.", "Målingerne er pseudonyme og begrænset til denne applikation.", "Afvis måling", "Dit afslag er gemt."),
            ["sv"] = new("Publikmätning", "Vi mäter besök för att förbättra tjänsten.", "Inga analyscookies eller webbläsarlagring används.", "Mätningarna är pseudonyma och begränsade till denna applikation.", "Avböj mätning", "Ditt avböjande har sparats."),
            ["fi"] = new("Yleisömittaus", "Mittaamme käyntejä palvelun parantamiseksi.", "Emme käytä analytiikkaevästeitä tai selaintallennusta.", "Mittaukset ovat pseudonyymejä ja rajattu tähän sovellukseen.", "Kieltäydy mittauksesta", "Kieltäytymisesi on tallennettu."),
            ["et"] = new("Külastatavuse mõõtmine", "Mõõdame külastusi teenuse parandamiseks.", "Me ei kasuta analüütikaküpsiseid ega brauseri salvestusruumi.", "Mõõtmised on pseudonüümsed ja piiratud selle rakendusega.", "Keeldu mõõtmisest", "Teie keeldumine on salvestatud."),
            ["lv"] = new("Apmeklējuma mērīšana", "Mēs mērām apmeklējumus, lai uzlabotu pakalpojumu.", "Netiek izmantotas analītikas sīkdatnes vai pārlūka krātuve.", "Mērījumi ir pseidonimizēti un attiecas tikai uz šo lietotni.", "Atteikties no mērīšanas", "Jūsu atteikums ir saglabāts."),
            ["lt"] = new("Lankomumo matavimas", "Matuojame apsilankymus, kad pagerintume paslaugą.", "Nenaudojami analitiniai slapukai ar naršyklės saugykla.", "Matavimai yra pseudoniminiai ir apriboti šia programa.", "Atsisakyti matavimo", "Jūsų atsisakymas išsaugotas."),
            ["ga"] = new("Tomhas lucht féachana", "Tomhaisimid cuairteanna chun an tseirbhís a fheabhsú.", "Ní úsáidtear fianáin anailíse ná stóras brabhsálaí.", "Tá na tomhais bréagainmnithe agus teoranta don fheidhmchlár seo.", "Diúltaigh don tomhas", "Sábháladh do dhiúltú."),
            // Maltese (mt): machine-written, needs a review by a native speaker (also the entries of the two other tables).
            ["mt"] = new("Kejl tal-udjenza", "Aħna nkejlu l-visti biex intejbu dan is-servizz.", "Ma jintużaw l-ebda cookies analitiċi jew ħażna tal-brawżer.", "Il-kejl huwa psewdonimu u limitat għal din l-applikazzjoni.", "Irrifjuta l-kejl tal-udjenza", "Ir-rifjut tiegħek ġie ssejvjat.")
        };

    private static readonly IReadOnlyDictionary<string, PrivacyLabels> Labels =
        new Dictionary<string, PrivacyLabels>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = new("Controller", "Contact", "Purpose", "Legal basis", "Hosting", "Detailed retention", "Session retention", "Anonymous aggregates", "Notice version"),
            ["fr"] = new("Responsable", "Contact", "Finalité", "Base légale", "Hébergement", "Conservation détaillée", "Conservation des sessions", "Agrégats anonymes", "Version de l’information"),
            ["nl"] = new("Verwerkingsverantwoordelijke", "Contact", "Doel", "Rechtsgrond", "Hosting", "Bewaartermijn detailgegevens", "Bewaartermijn sessies", "Anonieme aggregaten", "Versie van de informatie"),
            ["de"] = new("Verantwortlicher", "Kontakt", "Zweck", "Rechtsgrundlage", "Hosting", "Aufbewahrung der Detaildaten", "Aufbewahrung der Sitzungen", "Anonyme Aggregate", "Version des Hinweises"),
            ["es"] = new("Responsable", "Contacto", "Finalidad", "Base jurídica", "Alojamiento", "Conservación detallada", "Conservación de sesiones", "Agregados anónimos", "Versión del aviso"),
            ["it"] = new("Titolare", "Contatto", "Finalità", "Base giuridica", "Hosting", "Conservazione dei dettagli", "Conservazione delle sessioni", "Aggregati anonimi", "Versione dell’informativa"),
            ["pt"] = new("Responsável", "Contacto", "Finalidade", "Base jurídica", "Alojamento", "Conservação detalhada", "Conservação das sessões", "Agregados anónimos", "Versão da informação"),
            ["pl"] = new("Administrator", "Kontakt", "Cel", "Podstawa prawna", "Hosting", "Przechowywanie danych szczegółowych", "Przechowywanie sesji", "Anonimowe agregaty", "Wersja informacji"),
            ["cs"] = new("Správce", "Kontakt", "Účel", "Právní základ", "Hosting", "Uchování podrobných údajů", "Uchování relací", "Anonymní souhrny", "Verze informace"),
            ["sk"] = new("Prevádzkovateľ", "Kontakt", "Účel", "Právny základ", "Hosting", "Uchovávanie podrobných údajov", "Uchovávanie relácií", "Anonymné súhrny", "Verzia informácie"),
            ["sl"] = new("Upravljavec", "Kontakt", "Namen", "Pravna podlaga", "Gostovanje", "Hramba podrobnih podatkov", "Hramba sej", "Anonimni agregati", "Različica obvestila"),
            ["hr"] = new("Voditelj obrade", "Kontakt", "Svrha", "Pravna osnova", "Hosting", "Čuvanje detaljnih podataka", "Čuvanje sesija", "Anonimni agregati", "Verzija obavijesti"),
            ["hu"] = new("Adatkezelő", "Kapcsolat", "Cél", "Jogalap", "Tárhely", "Részletes adatok megőrzése", "Munkamenetek megőrzése", "Névtelen összesítések", "Tájékoztató verziója"),
            ["ro"] = new("Operator", "Contact", "Scop", "Temei juridic", "Găzduire", "Păstrarea datelor detaliate", "Păstrarea sesiunilor", "Agregate anonime", "Versiunea informării"),
            ["bg"] = new("Администратор", "Контакт", "Цел", "Правно основание", "Хостинг", "Съхранение на подробни данни", "Съхранение на сесии", "Анонимни агрегати", "Версия на уведомлението"),
            ["el"] = new("Υπεύθυνος επεξεργασίας", "Επικοινωνία", "Σκοπός", "Νομική βάση", "Φιλοξενία", "Διατήρηση λεπτομερών δεδομένων", "Διατήρηση συνεδριών", "Ανώνυμα συγκεντρωτικά στοιχεία", "Έκδοση ενημέρωσης"),
            ["da"] = new("Dataansvarlig", "Kontakt", "Formål", "Retsgrundlag", "Hosting", "Opbevaring af detaljerede data", "Opbevaring af sessioner", "Anonyme aggregater", "Informationsversion"),
            ["sv"] = new("Personuppgiftsansvarig", "Kontakt", "Ändamål", "Rättslig grund", "Drift", "Lagring av detaljuppgifter", "Lagring av sessioner", "Anonyma aggregat", "Informationsversion"),
            ["fi"] = new("Rekisterinpitäjä", "Yhteystieto", "Tarkoitus", "Oikeusperuste", "Hosting", "Yksityiskohtaisten tietojen säilytys", "Istuntojen säilytys", "Anonyymit koosteet", "Tietosuojaselosteen versio"),
            ["et"] = new("Vastutav töötleja", "Kontakt", "Eesmärk", "Õiguslik alus", "Majutus", "Üksikasjalike andmete säilitamine", "Seansside säilitamine", "Anonüümsed koondandmed", "Teabe versioon"),
            ["lv"] = new("Pārzinis", "Kontaktinformācija", "Nolūks", "Juridiskais pamats", "Mitināšana", "Detalizēto datu glabāšana", "Sesiju glabāšana", "Anonīmi apkopojumi", "Paziņojuma versija"),
            ["lt"] = new("Duomenų valdytojas", "Kontaktai", "Tikslas", "Teisinis pagrindas", "Priegloba", "Išsamių duomenų saugojimas", "Seansų saugojimas", "Anoniminės suvestinės", "Pranešimo versija"),
            ["ga"] = new("Rialaitheoir", "Teagmháil", "Cuspóir", "Bunús dlí", "Óstáil", "Coinneáil sonraí mionsonraithe", "Coinneáil seisiún", "Comhiomláin anaithnide", "Leagan an fhógra"),
            ["mt"] = new("Il-kontrollur tad-data", "Kuntatt", "L-iskop", "Il-bażi legali", "L-ospitar", "Żamma tad-dettalji", "Żamma tas-sessjonijiet", "Aggregati anonimi", "Verżjoni tal-avviż")
        };

    private static readonly IReadOnlyDictionary<string, TelemetryText> Telemetry =
        new Dictionary<string, TelemetryText>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = new("Technical telemetry", "This application sends technical data, such as errors and performance measurements, to monitor its operation. No content typed by users is sent.", "Retention of technical data"),
            ["fr"] = new("Télémétrie technique", "Cette application envoie des données techniques, comme les erreurs et les mesures de performance, pour surveiller son fonctionnement. Aucun contenu saisi par les utilisateurs n’est envoyé.", "Conservation des données techniques"),
            ["nl"] = new("Technische telemetrie", "Deze toepassing verstuurt technische gegevens, zoals fouten en prestatiemetingen, om de werking te bewaken. Er wordt geen door gebruikers ingevoerde inhoud verstuurd.", "Bewaartermijn technische gegevens"),
            ["de"] = new("Technische Telemetrie", "Diese Anwendung sendet technische Daten, etwa Fehler und Leistungsmessungen, um ihren Betrieb zu überwachen. Von Nutzern eingegebene Inhalte werden nicht gesendet.", "Aufbewahrung der technischen Daten"),
            ["es"] = new("Telemetría técnica", "Esta aplicación envía datos técnicos, como errores y mediciones de rendimiento, para supervisar su funcionamiento. No se envía ningún contenido escrito por los usuarios.", "Conservación de los datos técnicos"),
            ["it"] = new("Telemetria tecnica", "Questa applicazione invia dati tecnici, come errori e misurazioni delle prestazioni, per monitorarne il funzionamento. Non viene inviato alcun contenuto digitato dagli utenti.", "Conservazione dei dati tecnici"),
            ["pt"] = new("Telemetria técnica", "Esta aplicação envia dados técnicos, como erros e medições de desempenho, para monitorizar o seu funcionamento. Nenhum conteúdo introduzido pelos utilizadores é enviado.", "Conservação dos dados técnicos"),
            ["pl"] = new("Telemetria techniczna", "Ta aplikacja wysyła dane techniczne, takie jak błędy i pomiary wydajności, aby monitorować swoje działanie. Treści wpisywane przez użytkowników nie są wysyłane.", "Przechowywanie danych technicznych"),
            ["cs"] = new("Technická telemetrie", "Tato aplikace odesílá technické údaje, například chyby a měření výkonu, aby bylo možné sledovat její provoz. Obsah zadaný uživateli se neodesílá.", "Uchování technických údajů"),
            ["sk"] = new("Technická telemetria", "Táto aplikácia odosiela technické údaje, napríklad chyby a merania výkonu, aby bolo možné sledovať jej prevádzku. Obsah zadaný používateľmi sa neodosiela.", "Uchovávanie technických údajov"),
            ["sl"] = new("Tehnična telemetrija", "Ta aplikacija pošilja tehnične podatke, kot so napake in meritve zmogljivosti, za spremljanje delovanja. Vsebina, ki jo vnesejo uporabniki, se ne pošilja.", "Hramba tehničnih podatkov"),
            ["hr"] = new("Tehnička telemetrija", "Ova aplikacija šalje tehničke podatke, poput pogrešaka i mjerenja performansi, radi praćenja svog rada. Sadržaj koji unose korisnici ne šalje se.", "Čuvanje tehničkih podataka"),
            ["hu"] = new("Technikai telemetria", "Ez az alkalmazás technikai adatokat, például hibákat és teljesítménymérési adatokat küld a működésének felügyeletéhez. A felhasználók által beírt tartalmat nem küldi el.", "A technikai adatok megőrzése"),
            ["ro"] = new("Telemetrie tehnică", "Această aplicație trimite date tehnice, precum erori și măsurători de performanță, pentru a-și monitoriza funcționarea. Conținutul introdus de utilizatori nu este trimis.", "Păstrarea datelor tehnice"),
            ["bg"] = new("Техническа телеметрия", "Това приложение изпраща технически данни, като грешки и измервания на производителността, за да наблюдава работата си. Съдържание, въведено от потребителите, не се изпраща.", "Съхранение на техническите данни"),
            ["el"] = new("Τεχνική τηλεμετρία", "Αυτή η εφαρμογή στέλνει τεχνικά δεδομένα, όπως σφάλματα και μετρήσεις απόδοσης, για την παρακολούθηση της λειτουργίας της. Δεν αποστέλλεται περιεχόμενο που πληκτρολογούν οι χρήστες.", "Διατήρηση των τεχνικών δεδομένων"),
            ["da"] = new("Teknisk telemetri", "Denne applikation sender tekniske data, f.eks. fejl og ydelsesmålinger, for at overvåge driften. Indhold, som brugerne har indtastet, sendes ikke.", "Opbevaring af tekniske data"),
            ["sv"] = new("Teknisk telemetri", "Den här applikationen skickar tekniska data, till exempel fel och prestandamätningar, för att övervaka driften. Innehåll som användare har skrivit in skickas inte.", "Lagring av tekniska data"),
            ["fi"] = new("Tekninen telemetria", "Tämä sovellus lähettää teknisiä tietoja, kuten virheitä ja suorituskykymittauksia, toimintansa valvomiseksi. Käyttäjien kirjoittamaa sisältöä ei lähetetä.", "Teknisten tietojen säilytys"),
            ["et"] = new("Tehniline telemeetria", "See rakendus saadab tehnilisi andmeid, näiteks vigu ja jõudlusmõõtmisi, oma töö jälgimiseks. Kasutajate sisestatud sisu ei saadeta.", "Tehniliste andmete säilitamine"),
            ["lv"] = new("Tehniskā telemetrija", "Šī lietotne sūta tehniskus datus, piemēram, kļūdas un veiktspējas mērījumus, lai uzraudzītu savu darbību. Lietotāju ievadītais saturs netiek sūtīts.", "Tehnisko datu glabāšana"),
            ["lt"] = new("Techninė telemetrija", "Ši programa siunčia techninius duomenis, pavyzdžiui, klaidas ir našumo matavimus, kad būtų stebimas jos veikimas. Naudotojų įvestas turinys nesiunčiamas.", "Techninių duomenų saugojimas"),
            ["ga"] = new("Teiliméadracht theicniúil", "Seolann an feidhmchlár seo sonraí teicniúla, amhail earráidí agus tomhais feidhmíochta, chun a oibriú a mhonatóiriú. Ní sheoltar aon ábhar a chlóscríobhann úsáideoirí.", "Coinneáil sonraí teicniúla"),
            ["mt"] = new("Telemetrija teknika", "Din l-applikazzjoni tibgħat dejta teknika, bħal żbalji u kejl tal-prestazzjoni, biex timmonitorja t-tħaddim tagħha. L-ebda kontenut li jittajpjaw l-utenti ma jintbagħat.", "Żamma tad-dejta teknika")
        };

    public static string CurrentLanguage
    {
        get
        {
            var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return Texts.ContainsKey(language) ? language : "en";
        }
    }

    public static PrivacyText Current => Texts[CurrentLanguage];
    public static PrivacyLabels CurrentLabels => Labels[CurrentLanguage];
    public static TelemetryText CurrentTelemetry => Telemetry[CurrentLanguage];

    internal static int SupportedLanguageCount => Texts.Count;
    internal static IEnumerable<string> SupportedLanguages => Texts.Keys;
    internal static int SupportedLabelCount => Labels.Count;
}
