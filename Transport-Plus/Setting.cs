using Colossal.IO.AssetDatabase;
using Game.Input;
using Game.Modding;
using Game.Settings;
using Game.UI;

namespace TransportPlus
{
    [FileLocation(nameof(TransportPlus))]
    [SettingsUIGroupOrder(kMapGroup, kKeyGroup)]
    [SettingsUIShowGroupName(kMapGroup, kKeyGroup)]
    [SettingsUIKeyboardAction(kToggleAction, ActionType.Button, usages: new[] { Usages.kDefaultUsage }, interactions: new[] { "UIButton" })]
    public class Setting : ModSetting
    {
        public const string kSection = "Main";
        public const string kMapGroup = "Map";
        public const string kKeyGroup = "Keys";
        public const string kToggleAction = "TransportPlus.ToggleMenu";

        // ModSetting'in kurucusu SetDefaults'u çağırmaz. Çağrılmazsa modu ilk kez kuran herkeste
        // birleştirme mesafesi 0, aktarma mesafesi 0 ve vapurlar kapalı gelir (0.1'deki hata).
        public Setting(IMod mod) : base(mod) { SetDefaults(); }

        /// <summary>Bu mesafeden yakın duraklar haritada tek istasyon olur (metre).</summary>
        [SettingsUISection(kSection, kMapGroup)]
        [SettingsUISlider(min = 0, max = 300, step = 10, unit = Unit.kInteger)]
        public int MergeDistance { get; set; }

        /// <summary>Farklı hatlardaki iki istasyon bu mesafeden yakınsa aralarına aktarma bağlantısı çizilir (metre).</summary>
        [SettingsUISection(kSection, kMapGroup)]
        [SettingsUISlider(min = 0, max = 600, step = 25, unit = Unit.kInteger)]
        public int TransferDistance { get; set; }

        [SettingsUISection(kSection, kMapGroup)]
        public bool IncludeFerries { get; set; }

        /// <summary>Otobüs hatları ağ haritasında baştan açık mı gelsin. Kapalıyken de lejanttan açılabilir.</summary>
        [SettingsUISection(kSection, kMapGroup)]
        public bool ShowBusesOnMap { get; set; }

        /// <summary>Şehirde göster açıkken şehri beyaza boyayan bilgi görünümü. Kapalıyken rotalar normal şehrin üstüne çizilir.</summary>
        [SettingsUISection(kSection, kMapGroup)]
        public bool WhiteCity { get; set; }

        /// <summary>Otobüslerde LED hat tabelası (önde kod + yön, arkada kod, yanda kod + yön).</summary>
        [SettingsUISection(kSection, kMapGroup)]
        public bool LedSigns { get; set; }

        /// <summary>LED tabelaların çizildiği en uzak kamera mesafesi (m).</summary>
        [SettingsUIHidden] public int LedSignDistance { get; set; }

        /// <summary>İstasyon adları: 0 = otomatik (uzaktan yalnızca aktarma istasyonları), 1 = hep, 2 = kapalı. Harita penceresinden değişir.</summary>
        [SettingsUIHidden]
        public int StationNames { get; set; }

        /// <summary>Ayar dosyasının sürümü. 0.1'in kaydettiği sıfır değerleri bir kez düzeltmek için (bkz. Mod.Migrate).</summary>
        [SettingsUIHidden]
        public int SettingsVersion { get; set; }

        // Taksi ve şehirlerarası otobüs ayarları (menünün Taksi sekmesinden değişir)
        [SettingsUIHidden] public bool OutsideTaxis { get; set; }
        [SettingsUIHidden] public bool TaxiTariff { get; set; }
        [SettingsUIHidden] public int TaxiPerKm { get; set; }
        [SettingsUIHidden] public int TaxiNightPercent { get; set; }
        /// <summary>Kapatılan taksi modelleri (prefab adları, | ile ayrılmış).</summary>
        [SettingsUIHidden] public string TaxiModelsOff { get; set; }
        [SettingsUIHidden] public bool CoachMode { get; set; }
        /// <summary>Şehir dışından gelen otobüslerin modelleri (prefab adları).</summary>
        [SettingsUIHidden] public string CoachModels { get; set; }
        /// <summary>Ayrım açıkken modeli seçilmemiş şehir hatlarına yazılacak modeller; boşsa şehirlerarası olmayan hepsi.</summary>
        [SettingsUIHidden] public string CityBusModels { get; set; }

        /// <summary>Ağ haritasının teması: 0 İstanbul, 1 Londra, 2 Paris, 3 New York, 4 koyu (oyun). Harita penceresinden değişir.</summary>
        [SettingsUIHidden] public int MapTheme { get; set; }
        /// <summary>
        /// Elle işaretlenen ya da kaldırılan aktarmalar: "+x,z|x,z;-x,z|x,z" (istasyon konumları, metre). + ekler, - otomatik aktarmayı kaldırır.
        /// Konumla saklanır, çünkü istasyonların varlık numaraları kayıt yüklenince değişebilir.
        /// </summary>
        [SettingsUIHidden] public string ManualTransfers { get; set; }
        /// <summary>Aktarma indirimi (%): bir hattan inip süre içinde başka bir hatta binen yolcunun ikinci biletinden düşülür. 0 = kapalı.</summary>
        [SettingsUIHidden] public int TransferDiscount { get; set; }
        /// <summary>Aktarma süresi (oyun dakikası): ilk inişten sonra bu süre içinde binilen hat indirimli sayılır.</summary>
        [SettingsUIHidden] public int TransferWindow { get; set; }
        /// <summary>Şehirde göster zemini: 0 açık (beyaz), 1 koyu. Beyaz şehir ayarı kapalıysa zemin boyanmaz.</summary>
        [SettingsUIHidden] public int CityStyle { get; set; }
        /// <summary>Kalkış kontrolü: "bus#12=1,0;tram#3=2,10" (tür#hat numarası=kip,dakika). Bkz. DepartureControlSystem.</summary>
        [SettingsUIHidden] public string LineDispatch { get; set; }

        /// <summary>Transport+ menüsünü açıp kapatan tuş. Varsayılan: Shift+T.</summary>
        [SettingsUISection(kSection, kKeyGroup)]
        [SettingsUIKeyboardBinding(BindingKeyboard.T, kToggleAction, shift: true)]
        public ProxyBinding ToggleMenuBinding { get; set; }

        [SettingsUISection(kSection, kKeyGroup)]
        public bool ResetBindings
        {
            set { ResetKeyBindings(); }
        }

        public override void SetDefaults()
        {
            MergeDistance = 80;
            TransferDistance = 250;
            IncludeFerries = true;
            ShowBusesOnMap = false;
            WhiteCity = true;
            LedSigns = true;
            LedSignDistance = 600;
            StationNames = 0;
            SettingsVersion = 0;
            OutsideTaxis = true;
            TaxiTariff = false;
            TaxiPerKm = 30;
            TaxiNightPercent = 150;
            TaxiModelsOff = "";
            CoachMode = false;
            CoachModels = "";
            CityBusModels = "";
            MapTheme = 0;
            ManualTransfers = "";
            TransferDiscount = 0;
            TransferWindow = 90;
        }
    }
}
