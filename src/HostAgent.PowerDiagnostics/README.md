# HostAgent Power Diagnostics

Samostatný modul pro diagnostiku napájení, baterie a spánku ve Windows a pro
řízené přepínání plánu napájení a AC/DC timeoutů. Nemá závislost na HostAgent
Service, Helper, IPC, Orbit ani na dalších částech produktu.

## Struktura

- `Models/` – neměnné snapshoty (`PowerDiagnosticsSnapshot`), enumy a surová data (`PowerRawData`).
- `Native/PowerNativeMethods.cs` – `GetSystemPowerStatus`, `PowerGetActiveScheme`, `GetPwrCapabilities`
  a přesná ABI struktura `SYSTEM_POWER_CAPABILITIES` podle `winnt.h` včetně `BATTERY_REPORTING_SCALE[3]`.
- `Native/BatteryNativeMethods.cs` – SetupDi enumerace `GUID_DEVINTERFACE_BATTERY`, `CreateFileW`,
  `IOCTL_BATTERY_QUERY_TAG`, `IOCTL_BATTERY_QUERY_INFORMATION`, `IOCTL_BATTERY_QUERY_STATUS`
  a testovatelný adaptér. Úrovně dotazů odpovídají Windows SDK: `BatteryInformation = 0`,
  `BatteryDeviceName = 4`, `BatteryManufactureName = 6`, `BatteryUniqueID = 7`,
  `BatterySerialNumber = 8`.
- `Native/PowerControlNativeMethods.cs` – testovatelný adaptér pro `PowerEnumerate`,
  `PowerGetActiveScheme`, `PowerReadFriendlyName`, `PowerReadAC/DCValueIndex`,
  `PowerWriteAC/DCValueIndex` a `PowerSetActiveScheme`.
- `Providers/BatteryInformationReader.cs` – čtení kapacity/opotřebení podle oficiálního
  příkladu Microsoftu: SetupDi, tag pro každý dotaz, kontrolní sentinely, relativní kapacita
  `BATTERY_CAPACITY_RELATIVE = 0x40000000` a ověření identity ze stejné baterie.
- `Providers/WindowsPowerControl.cs` – výčet plánů, přepnutí plánu a změna timeoutu vázaná
  na očekávaný GUID aktivního plánu; po zápisu plán znovu aktivuje a ověří read-back.
  Po částečném neúspěchu znovu přečte skutečný aktivní plán a uloženou hodnotu.
- `Providers/PowerCfgProbe.cs` – read-only čtení `powercfg /getactivescheme`,
  `/query SCHEME_CURRENT` a `/a` (4s timeout, skryté okno) pro nezávislé ověření.
- `Providers/PowerCfgVerifier.cs` – porovnání snapshotu s výstupy `powercfg`.
- `Providers/SimulatedPowerDataProvider.cs` – deterministické scénáře pro testy a demo.
- `PowerDiagnosticsEvaluator.cs` – čistá evaluace surových dat na snapshot (bez I/O).
- `PowerDiagnosticsService.cs` – asynchronní načítání, serializace, zrušení a ošetření chyb.
- `Localization/PowerDiagnosticsText.cs` – lokalizace CS/EN/DE včetně stavů a chybových kódů.

## Chování diagnostiky a řízení

- Diagnostické čtení je read-only. Řídicí operace mění pouze aktivní plán napájení nebo
  timeouty spánku/vypnutí displeje, a to výhradně po výslovném volání z UI.
  Modul nikdy nevyvolává uspání, restart, vypnutí, nezasahuje do registru, nesbírá
  soukromá data a nekomunikuje po síti.
- `GetSystemPowerStatus`: neznámé hodnoty (`AC_LINE_UNKNOWN`, `BATTERY_FLAG_UNKNOWN`,
  `BATTERY_PERCENTAGE_UNKNOWN`, `BATTERY_LIFE_TIME_UNKNOWN`, `SYSTEM_STATUS_FLAG_UNKNOWN`)
  se zobrazí jako `Unknown`/`NotAvailable`, nikdy se nedopočítávají.
- Timeouty jsou `PowerTimeout` (`Unknown`, `Unavailable`, `Never`, `Timed`). Nulový timeout
  znamená `Never` („Nikdy“), `uint.MaxValue` je `Unknown`.
- `HibernateSupported` (firmware S4) je oddělené od `HibernateEnabled` (hibernační soubor)
  a `HibernateAvailability` (`Available`/`Disabled`/`Unsupported`/`Unknown`).
- `FastSystemS4` a `Hiberboot` jsou dva samostatné příznaky `SYSTEM_POWER_CAPABILITIES`;
  `FastSystemS4` znamená podporu hybridního spánku (`HybridSleepSupported`) a `Hiberboot`
  je samostatný příznak podpory rychlého startu. Nikdy se nezaměňují.
- Pokud `GetSystemPowerStatus` pozitivně hlásí baterii, ale enumerace bateriových zařízení
  vrátí nula zařízení, výsledek není „bez baterie“: `BatteryPresent` zůstává `true`,
  `BatteryHealth.Availability` je `Partial` a důvod je `battery_enumeration_mismatch`.
  Explicitní `BATTERY_FLAG_NO_BATTERY` ze systému má přednost.
- Kapacita a opotřebení baterie se spočítají pouze tehdy, když:
  - existuje právě jedno bateriové zařízení,
  - všechna data pocházejí ze stejného zařízení a stejného platného `BatteryTag`,
  - kapacita není relativní (`BATTERY_CAPACITY_RELATIVE`),
  - návrhová i plně nabitá kapacita nejsou sentinel `0`/`0xFFFFFFFF` a poměr je rozumný,
  - identita (`BatteryUniqueID` nebo `BatterySerialNumber`) je přečtena a tag se po dotazech nezměnil.
  Jinak je sekce `Unavailable` s důvodem (`no_battery`, `multiple_or_unverified_batteries`,
  `capacity_unverified`, `capacity_inconsistent`, `battery_enumeration_mismatch`, `api_unavailable`).
- Změna timeoutu vyžaduje očekávaný GUID aktivního plánu. Pokud se aktivní plán mezitím
  změnil, operace se odmítne (`control_plan_changed`) bez zápisu. Po zápisu se plán znovu
  aktivuje (`PowerSetActiveScheme`) a ověří se aktivní GUID i read-back hodnota.
  Výsledek rozlišuje `ConfigurationSaved`, `SchemeActivated`, `ReadBackVerified` a
  `ActualActiveSchemeGuid`; po částečném neúspěchu (`control_activation_failed`,
  `control_readback_failed`, `control_readback_mismatch`) se znovu přečte skutečný aktivní
  plán a hodnota uložená v cílovém plánu. UI po každé řídicí operaci obnoví snapshot, takže
  zobrazuje skutečný stav Windows, nikoli jen požadavek uživatele.

## Integrační kontrakt pro budoucí napojení do HostAgent/Orbit

1. **Vytvoření služby** – `new PowerDiagnosticsService(new WindowsPowerDataProvider())`
   pro produkci, `SimulatedPowerDataProvider(PowerSimulationScenario.*)` pro testy/demo.
   Službu i poskytovatele držte stabilní pro daný režim; při změně režimu starý snapshot
   zneplatněte a vyžádejte čerstvá data.
2. **Aktualizace** – `Task<PowerDiagnosticsSnapshot> RefreshAsync(CancellationToken)`.
   P/Invoke běží v `Task.Run`, `powercfg` asynchronně, volání jsou serializovaná semaforem;
   zrušení vrací `RunState = Canceled` místo výjimky.
3. **Ověření** – `await PowerCfgVerifier.VerifyAsync(snapshot, ct)` pro živá data; simulace
   vrací `NotRun("simulated")`.
4. **Snapshot** – `MeasuredAtUtc`, `RunState`, `ErrorCode`, `ErrorMessage`, `PowerSupply`,
   `PowerPlan`, `SleepCapabilities`, `BatteryHealth`, `PowerCfgVerification`, `SectionFailures`,
   `DataSource`, `IsSimulated`. Každá sekce má `Availability`, `DataSource` a případný důvod.
5. **Řízení** – `ReadPlanCatalogAsync(ct)`, `SetActivePlanAsync(guid, ct)` a
   `SetTimeoutAsync(expectedActiveSchemeGuid, target, timeout, ct)`. Všechny operace jsou
   serializované se čtením, při zrušení vrací `Canceled`. Před změnou timeoutu vždy použijte
   GUID z aktuálního snapshotu; při `control_plan_changed` znovu načtěte data. Po každém
   výsledku změny timeoutu zkontrolujte `ConfigurationSaved`, `SchemeActivated`,
   `ReadBackVerified`, `ActualActiveSchemeGuid` a `ReadBackTimeout`, a přeneste skutečný
   stav do UI před zobrazením dalších hodnot.
   Simulační režim nikdy nesmí volat živého poskytovatele a naopak.
6. **Lokalizace** – `PowerDiagnosticsText.Get(languageCode, key)` a `Format*` helpery;
   kódy `cs-CZ`/`en`/`de` lze mapovat z kultur Desktopu.
7. **UI** – nejdřív souhrnné karty, technické detaily (GUID, API, kódy selhání, ověření)
   do rozbalitelné sekce; při `RunState != Succeeded` zobrazit lokalizovaný `ErrorCode`
   a `ErrorMessage`; při `BatteryPresent == false` kompaktní stav bez baterie.
   Během načítání blokovat zápisy, na změnu režimu okamžitě zneplatnit starý snapshot
   a ignorovat opožděné výsledky původního režimu.

## Ověřené výsledky a limity

- Build `HostAgent.PowerDiagnostics` (Release): 0 warnings / 0 errors.
- Build `HostAgent.PowerDiagnostics.Tests` (Release): 0 warnings / 0 errors.
- Build `PowerDiagnostics.Demo` (Release): 0 warnings / 0 errors.
- Deterministické testy `HostAgent.PowerDiagnostics.Tests` (Release): 116/116 passed
  (ABI `SYSTEM_POWER_CAPABILITIES`, smluvní hodnoty IOCTL a úrovní baterie proti Windows SDK,
  bateriový SetupDi/IOCTL adaptér, mapování `FastSystemS4`/`Hiberboot`, rozpor baterie,
  řízení plánu/timeoutů včetně obnovy stavu po částečném neúspěchu přes simulovaný nativní
  adaptér, evaluace, lokalizace, služba a zrušení).
- Živé smoke testy (`LiveProviderSmokeTests`) jsou záměrně vyloučené z deterministického běhu.
  V tomto kroku nebyly spuštěny bez samostatného schválení prostředí.
- Živé ověření na desktopu bez baterie (z předchozího běhu): AC napájení, `no_battery`
  bez tvrzeného ověření baterie, aktivní plán Vysoký výkon, sleep AC/DC = Never,
  displej 1200 s AC / 600 s DC, S3 dostupné, S4 firmware podporované, hibernace vypnutá,
  Modern Standby nepodporováno, `powercfg` ověření `Match`.
- Ověření na notebooku s reálnou baterií (skutečné úrovně `BatteryDeviceName`/`ManufactureName`/
  `UniqueID`/`SerialNumber`, kapacita/opotřebení), Modern Standby, hybridního spánku a
  hibernace v aktivním stavu nebylo na tomto desktopovém hostiteli možné; pokryto
  deterministickými simulacemi a falešnými nativními adaptéry. Reálné čtení baterie a živé
  `PowerSetActiveScheme`/`PowerWrite*ValueIndex` zůstávají neověřené.
- Živé zápisy nebyly v tomto kroku prováděny; před nasazením je nutné samostatně
  schválit testovací prostředí a ověřit skutečné přepnutí plánu, změnu timeoutu a chování
  po částečném selhání aktivace.
- Parser `powercfg /a` rozpoznává anglické názvy stavů; jiné jazykové mutace výstupu
  nejsou ověřené.
