# HostAgent.AutomationCenter – izolovaný simulační modul

Tento modul je samostatný, čistě syntetický prototyp budoucího Automation & Repair Center. Všechny výsledky nesou označení `SIMULATION`; modul nečte reálnou telemetrii, neprovádí systémové akce, nic neukládá a není napojený na službu, CLI, instalátor ani distribuční pipeline.

## Bezpečnostní hranice

- Všechna pravidla jsou ve výchozím nastavení vypnutá. Povolení je výslovná změna konfigurace v paměti.
- Allowlist obsahuje pouze tři typované akce:
  - `LowFreeSpaceMaintenancePreview` / `PreviewQuarantineCurrentUserTemp` – simulovaný náhled karantény dočasných souborů aktuálního uživatele; vratné, ale netvrdí uvolnění místa na disku.
  - `SustainedCpuLoadGuidance` / `ShowCpuDiagnosticGuidance` – pouze informační doporučení; nelze spustit a neukončuje procesy.
  - `ReversibleSyntheticCacheReset` / `SimulateResetSyntheticCache` – pouze syntetický mock cíl; vratné a bez tvrzení o uvolnění disku.
- Každý kandidát je `IsSimulationOnly=true` a příčina je vždy `CauseCertainty.InferenceOnly`. Naměřené důkazy a odvození jsou v modelu i UI oddělené.
- Rizikové příznaky `SecurityRisk`, `FirmwareRisk`, `PrivilegeRisk`, `DestructiveIntent` a `UnknownRisk` akci zablokují.
- Neplatná identita cíle, ne-UTC čas, neplatný snapshot, konfliktní evidence, chybějící, zastaralá, budoucí, částečná, nedostupná, odepřená nebo nejistá evidence vedou k fail-closed stavu bez návrhu akce.
- Náhled je vydán interním bounded úložištěm a při provedení se ověřuje shoda celého vydaného náhledu. Simulátor znovu přepočte autoritativní parametry akce, descriptor, cíl a snapshot a ověří vazbu expirace; změna kteréhokoli z těchto polí, neznámý nebo zmanipulovaný náhled se odmítne ještě před voláním adaptéru.
- Cross-profile náhledy jsou odmítnuty: například low-space náhled s parametry syntetického cache resetu nebo cache náhled s low-space parametry se nikdy nedostane k adaptéru.
- Provedení vyžaduje výslovné potvrzení uživatelem. `ExecutionLedger` atomicky ověří eskalaci, překryv cíle, kapacitu, cooldown a limity pokusů/provedení a současně rezervuje cíl a zapíše pokus a provedení.
- Bounded ledger při dosažení kapacity další záznamy odmítne a zůstane fail-closed. Nedochází k tiché evikci ani k resetu limitů; kapacitu lze uvolnit pouze explicitním vyčištěním.
- Zrušení před dispatchí vrátí `Cancelled` bez volání adaptéru, bez zápisu pokusu a bez eskalace. Zrušení nebo nejistota po dispatchi se klasifikují jako `Uncertain` s lidskou eskalací, bez návodu na automatické opakování; stejný náhled již nelze znovu spustit.
- Úspěch vyžaduje nezávislý readback, který potvrdí vratný stav. Selhání, nejistota nebo nesoulad readbacku nejsou úspěch; vyžadují lidskou eskalaci a automatické opakování zastaví.
- Žádná allowlistovaná akce nesmí tvrdit uvolnění místa na disku. Karanténa místo neuvolňuje a simulátor takový readback odmítne jako nesoulad.

## Syntetické scénáře

`SyntheticScenarioCatalog` nabízí 19 deterministických scénářů bez reálných vstupů:

- zdravý stav, nízké volné místo, trvalé zatížení CPU, vratný reset syntetické cache,
- chybějící, zastaralá a částečná evidence,
- blokace bezpečnostním, firmware, privilegovaným, destruktivním a neznámým rizikem,
- neplatná identita cíle, konfliktní evidence,
- vyčerpaný retry limit, zrušení, nejistý výsledek, selhání a nesoulad readbacku.

Scénáře mění pouze syntetické snapshoty a skripty `SyntheticSimulationAdapter`. Adaptér umí simulovat úspěch, selhání, zrušení, nejistotu a nesoulad readbacku; žádnou skutečnou akci neprovádí.

## WPF demo

Projekt `tools/AutomationCenter.Demo` je samostatné WPF demo bez nových balíčků. Obsahuje:

- přehled pravidel se stavem zapnuto/vypnuto, posledním během a navrhovanou akcí,
- detail pravidla s oddělenými důkazy a odvozením, příčinou, nutností, rizikem, předpoklady, plánem ověření a chybějící evidencí,
- editor pravidel v paměti (povolení, prahy, max. stáří evidence, cooldown, limity pokusů/provedení, okno limitu a platnost náhledu),
- výběr scénáře, vyhodnocení, vytvoření náhledu, výslovné potvrzení, asynchronní simulaci, zrušení a zahození náhledu,
- výsledek a bounded historii včetně readbacku, důvodu selhání, dalšího kroku, eskalace, vratného obnovení a faktu, že karanténa neuvolňuje disk,
- globální kill switch, přepínání CS/EN/DE a vždy viditelné označení `SIMULATION`.

## Integrační kontrakt budoucího schváleného adaptéru

Rozhraní `ISimulatedActionAdapter` je v tomto prototypu určeno výhradně pro syntetické adaptéry. Napojení reálného adaptéru není součástí této změny a vyžaduje samostatný schválený návrh, bezpečnostní review a výslovné oprávnění vlastníka.

Budoucí adaptér musí splňovat alespoň:

- přijímat pouze typovaný `SimulatedActionRequest` vázaný na allowlistované pravidlo, akci, cíl, snapshot a parametry; odmítnout neplatné požadavky a zachovat `IsSimulationOnly` / `SimulationLabel`,
- používat pouze typované operace bez untyped shell příkazů, skrytého fallbacku a obcházení OS oprávnění,
- vracet výslovný výsledek (`Succeeded`, `Failed`, `Cancelled`, `Uncertain`) a nezaměňovat nejistotu za úspěch,
- poskytnout nezávislý readback, který potvrdí skutečný vratný stav; bez potvrzení nesmí být výsledek považován za úspěch,
- respektovat zrušení, kill switch, expiraci náhledu, souběhový zámek cíle a limity ledgeru,
- nikdy netvrdit uvolnění disku ani jiný dopad, který nebyl nezávisle potvrzen.

## Build a testy

Z kořene repozitáře:

```powershell
dotnet test tests/HostAgent.AutomationCenter.Tests/HostAgent.AutomationCenter.Tests.csproj -c Release --nologo
dotnet build tools/AutomationCenter.Demo/AutomationCenter.Demo.csproj -c Release --nologo
```

## Co není implementováno

- živé akce, zásahy do souborového systému, procesů, služeb nebo registru,
- reálná telemetrie a kolektory,
- persistence nastavení, ledgeru nebo historie,
- systémové integrace, IPC, služba, CLI, installer nebo distribuční balíček,
- externí beta, podepisování a vydání.

Modul je určen pouze pro izolované syntetické ověření chování, bezpečnostních bran a uživatelského toku.
