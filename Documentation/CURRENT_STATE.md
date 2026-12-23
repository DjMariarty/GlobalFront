# GlobalFront Current State

> Быстрый handoff для AI-агента • обновлено 2026-12-23

## Current Phase

**Phase 6: Playable Client Slice & Content Presentation (Шаг 6.1) — продолжение.**
Пакеты аудита-ремедиации 1, 2, 3A и 3B-1 закоммичены в `main`; база — `d682c71`.
Поверх неё проверен пакет **3B-2** (находка **10 P1** и находка **28 P2**), подготовленный к независимому ревью и коммиту.

## Base and Verified 3B-2 Composition

- **SHA базы:** `d682c71` (ветка `main`, Windows, Unity `6000.6.2f1`, URP `17.6.0`, uGUI `2.6.0`).
- **Состав 3B-2:** стартовая экономика 1v1, строитель из HQ, симметричные стартовые `SupplyDock`, постраничные меню производства/строительства, нулевые GC-аллокации при переключении страниц, актуализация документации.
- **Сетевой контракт истощения доков:** отдельный публичный broadcast `TransportMessageType.SupplyDockState` (opcode `16`, версия `1`, тело `Version + DockCount + DepletedFlags`); два фиксированных дока адресуются стабильными индексами `0/1`; приватные данные владельца (кредиты/очереди) не передаются; формат аддитивный к `PlayerStateSync` (opcode 15 v2 не изменён).
- **Идентификаторы доков:** `0x8000000000000001`/`0x8000000000000002` — вне диапазона авто-выдаваемых unit id, в ростер не входят.

## What Is Implemented and Verified in Rules (Packages 1, 2, 3)

- **Пакет 1 (1A/1B/1C):** канонические правила и матрицы каталога, `FactionRosterCompletenessValidator`, отложенное исполнение команд, проверка готовности производителей.
- **Пакет 2 (2A/2B):** единый учёт гибели/очистки, реестры размещения и экономики, устойчивые границы размещения/очередей.
- **Пакет 3 (3A + 3B-1 + 3B-2):** `ProductionRegistry` и дайджест производства; единственный владелец позиции сборщика (3B-1); правило **HQ → свой фракционный строитель** для USA/China/GLA/Russia/NATO — 73 уникальные пары, 146 разрешённых и 117454 запрещённых комбинаций на 140 строках каталога × 6 вариантов `playerFaction`; HQ учитывается отдельно от фабрик.
- **Меню (находка 10):** `ProductionMenuPresenter` (4 кнопки/страница) и `BuildMenuPresenter` (6 кнопок/страница) с кнопками `<`/`>` и индикатором `page/pages`; кэш подписей, имён и цен; переключение страниц только меняет active-state заранее созданных элементов → **0 блоков `GC.Alloc`** после прогрева; хоткеи `1–4` (производство) и `1–6` (строительство) применяются к текущей странице; смена `EntityId`/чертежа/фракции сбрасывает страницу, обновление баланса/очереди того же производителя её сохраняет; недоступные слоты (пустой слот, недостаток кредитов, полная очередь 9/9) не отправляют команду, не расходуют Sequence и не запускают размещение ни мышью, ни хоткеем; подписи 44×36 автоматически подбирают размер шрифта (`HudButtonLabelFit`) и реально отображают длинные имена и цены без обрезания (проверено `TextGenerator` bounds + characterCountVisible для `Coalition Logistics Hub`, `Missile Defender`, `Propaganda Tower`); кнопки `<`/`>` имеют `raycastTarget=true`, а панель зарегистрирована в `TacticalHudPointerBlocker` (проверено реальным путём ввода `UnitSelectionDriver`).
- **Имена:** все доступные юниты/строители/сборщики и здания пяти фракций имеют индивидуальные подписи (например, USA 174 `Dozer`, 109 `Chinook`; China 224 `Dozer`, 222 `Supply Truck`; GLA 373 `Worker`, 323 `Scrap Truck`; Russia 424 `IMR Medvezh`, 434 `КЗКТ-74281`; NATO 524 `CEV Kodiak`, 534 `Heavy Hauler`; USA 160 `Drop Zone`, 115 `Airfield` как здание).
- **Доки и размещение:** общий `RtsSupplyDockLayout` (±68 000 мм, footprint 4×4 клетки, стартовый запас 30 000 $) для сервера и клиента; регистрация в `SupplyEconomyRegistry` и `BuildingPlacementRegistry`; запрет постройки поверх дока на сервере и красный призрак на клиенте по одному strict-AABB правилу; после истощения док остаётся видимым, приглушённым и сохраняет footprint. Визуал и блокировка footprint на клиенте включены строго при `RosterMode == RtsStartingBase && TopologyMode == Skirmish1v1` (`SupplyDocksEnabled`); в `RtsStartingBase + Team2v2` и `PrototypeArmies` доков и блокировки нет даже при получении пакета состояния.
- **Синхронизация истощения:** `SupplyDockStateSyncEmitter` отправляет публичные флаги при attach/reattach, при изменении флагов и повторяет отказ через тик/паузу; `ClientTransportReplicationBridge` валидирует и сбрасывает состояние на границе сессии; локальный loopback читает `MatchServer` напрямую. Проверены удалённая доставка (включая расход последней порции другим игроком), поздняя синхронизация, реконнект на паузе и повтор после отказа отправки.
- **Очередь производства:** `SimulationConstants.MaxProductionQueueSlots = 9` слотов.
- **Документация (находка 28):** `README.md`, `README_FIRST_RUN_RU.md` и этот файл отражают фактические результаты и разделяют реализованное/доступное/оставшееся; исторические сертификаты в `Artifacts/` и `Documentation/Phases/` не переписывались.

## What Is Available in a 1v1 RTS Match

- Старт `MatchRosterMode.RtsStartingBase` + `MatchTopologyMode.Skirmish1v1`: HQ, фракционный строитель, $10 000 и два симметричных `SupplyDock`; `PrototypeArmies` и `Team2v2` не изменены.
- Постройка зданий через призрак и постраничное меню строителя (включая `SupplyCenter`, `WarFactory`, `PowerPlant`, `Barracks`, `Airfield`, `Drop Zone`, оборону и супероружие); `Airfield` строится как здание, производство авиации остаётся выключенным.
- Постраничное меню производства: HQ заказывает своего строителя; Barracks/WarFactory сохраняют матрицу ролей; все видимые кнопки проходят `ProductionRules.CanProduceBlueprint`.
- Реальная добыча: `SupplyCenter` ($1500) + `WarFactory` ($2000) + `Chinook` ($1400) = $4900; остаток $5100; 17 полных разгрузок по $300 дают ровно +$5100, `TotalHarvestedCredits` растёт с 10 000 до 15 100, баланс достигает $10 200 (> $10 000). Баланс сервера и клиента совпадает после доставки свежего снимка.
- Потеря стартового строителя восстанавливается заказом нового строителя в HQ; вышедший строитель строит здание.
- Победа в 1v1: уничтожение всех необходимых для победы сущностей соперника (HQ, строитель, прочие живые сущности с учётом `CombatRelation`), строгий `Outcome.IsTerminal == true`, `Outcome.Kind == BattleOutcomeKind.Victory`, победитель — `PlayerOne`.

## What Remains in the Second Echelon

- Находки аудита `12–19`, `21`, `23–27`, включая `OilDerrick`/нефтяные вышки; в объём 3B-2 не входили.
- Характеристика переполнения очереди дока `>16` из 3B-1 — отдельное замечание вне объёма 3B-2.
- Продвинутый pathfinding по сложной местности и последующие шаги Phase 6.

## Tests (verified on base `d682c71` + 3B-2, Windows)

- **EditMode:** **2194 / 2194 passed**, 0 failed, 0 skipped.
  - XML: `../.scratch/3B2_followup_editmode.xml`; лог: `../.scratch/3B2_followup_editmode.log`.
- **PlayMode:** **26 / 26 passed**, 0 failed, 0 skipped.
  - XML: `../.scratch/3B2_followup_playmode.xml`; лог: `../.scratch/3B2_followup_playmode.log`.
- **Воспроизведение ограничений базы `d682c71`:** 9/9 регрессий базового поведения падают на изолированной копии d682c71; XML: `../.scratch/3B2_fails_before.xml`, лог: `../.scratch/3B2_fails_before.log`.
- **Fails-before доработки ревью (снимок 3B-2 до исправлений):** 6/25 регрессий падают (2v2 и PrototypeArmies доки/блокировка, недоступные кнопки/хоткеи обоих меню, обрезание подписей `Pathfinder $1500`); XML: `../.scratch/3B2_followup_fails_before.xml`, лог: `../.scratch/3B2_followup_fails_before.log`; после исправлений targeted **25/25 passed** (`../.scratch/3B2_followup_targeted.xml`).
- **Живой плейтест** через штатный путь `GlobalFront/Playtest/Launch Playable RTS Match (1v1 Base & Build)` (`LaunchPlayableFromMenu`, PlayMode): стартовые доки видимы (скриншоты `../.scratch/3B2_followup_live_docks.png`, `3B2_followup_live_after_cycle.png`), `SupplyCenter` ($8500) + `WarFactory` ($6500) + `Chinook` на странице 2 ($5100), реальная добыча (`TotalHarvestedCredits 10 000 → 10 300 → 10 900`, credits `5 400 → 5 500`, клиент == сервер после свежего снимка), заказ `Dozer` из HQ (2 строителя), консоль 0 errors / 0 warnings, `UnitViewPool`: `created=102`, `inUse=6`, `rejected=0`, `grow=0`; XML: `../.scratch/3B2_followup_live.xml`.
- **Как запустить игровой 1v1 и начальный экономический цикл:** меню `GlobalFront/Playtest/Launch Playable RTS Match (1v1 Base & Build)` → выделить `Dozer` → построить `Supply Center ($1500)` и `War Factory ($2000)` через страницы меню строительства (`<`/`>`, хоткеи `1–6`) → выделить `War Factory`, страница 2 меню производства (`2/2`, хоткеи `1–4`), купить `Chinook ($1400)` → 17 полных разгрузок по `$300` возвращают `+$5100` (баланс `$10 200`); `HQ` заказывает `Dozer` на странице `1/1`. Отдельный сетевой запуск: меню `GlobalFront/Playtest/Launch 400-Unit Dedicated Match` или CLI `-dedicatedServer`/`-connect` + `-topology 1v1|2v2`.
- **Компиляция:** 0 errors; новых предупреждений 0. В полном batch-логе остаются два предсуществующих `CS0067` в тестовых заглушках `NoopUplink` (`AuthoritativeConstructionBridgeTests.cs`, `ClientMessageSessionTokenTests.cs`), воспроизводимых на base `d682c71`.

## Open Issues (out of 3B-2 runtime scope)

- **Вместимость `ProductionQueueRegistry`:** реестр выделяет фиксированные массивы на `SimulationConstants.MaxProductionBuildings = 128` производителей (`_buildings[128]`, `_queueItems[128 × 9]`). При заполнении 128 слотов `TryRegisterBuilding` возвращает `false` (129-й производитель не регистрируется), а `AdvanceTick` требует completion-span не меньше 128. Runtime этого механизма в 3B-2 не менялся; вопрос зафиксирован отдельным открытым пунктом для последующей доработки.
- Находки второго эшелона `12–19`, `21`, `23–27` и переполнение очереди дока `>16` из 3B-1 остаются вне объёма 3B-2.

## Targeted Test Migrations (documented)

1. `ProductionMatrixRemediationTests.cs` — независимый эталон расширен на 5 пар `HQ → свой строитель` (73 уникальные пары, 146/117454 комбинации; USA 12, China 14, GLA 17, Russia 16, NATO 14; HQ отдельно от фабрик/казарм).
2. `FactoryProductionTests.cs` — ожидание HQ мигрировано с «не производственное здание» на «производственное здание с меню строителя»; добавлена отдельная проверка, что `SupplyCenter`/`PowerPlant`/Defense остаются непроизводственными.
3. `PlayerStateSyncTransportTests.cs` — гейт опкодов: `16` теперь принимается как аддитивный `SupplyDockState` v1; отклонение сохраняется для `17` и выше.
4. `BuildingPlacementTests.cs` — ожидание клика по серой кнопке при недостатке кредитов мигрировано: теперь клик не запускает размещение, после восстановления кредитов кнопка снова стартует `Supply Center (112)`.

## Important Constraints

- Current runtime: `ServerHost` (engine-independent, `GlobalFront.Server`) владеет `MatchServer`, `TickDriver` и `SessionManager`; `LocalMatchHost` — клиентская обёртка, добавляющая `BindReconnectCoordinator`.
- Server tick lifecycle отделён от Unity client lifecycle (ADR-007); session/player identity — server-authoritative слой (ADR-008).
- Сетевой транспорт: LiteNetLib / `OwnDatagramCarrier` за `INetworkCarrier` (ADR-009); reconnect/resync с тактической паузой и 5-секундным countdown.
- Презентационный стек Phase 3 доказал Zero-GC steady state на 400 активных юнитах; полный кадр с URP/Editor в этот контракт не входит.
- Product 1.0 включает пять основных фракций (NATO, Russia, China, GLA, USA); подфракции не входят в 1.0.
- Не считать будущий roadmap фактом реализации.

## Read Next

- [Phase 04](Phases/Phase_04_Multiplayer_Integration.md)
- [Phase 05](Phases/Phase_05_Five_Factions.md)
- [Phase 06](Phases/Phase_06_Content_Maps_Presentation.md)
- [Architecture](ARCHITECTURE.md)
- [Project Status](PROJECT_STATUS.md)
