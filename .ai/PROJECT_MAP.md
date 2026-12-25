# Карта POE2Radar

[Решение](../POE2Radar.slnx) содержит три проекта. Overlay и Research зависят от Core.

- [Core](../src/POE2Radar.Core/) — `ProcessHandle`, `MemoryReader`, `Native/` и проекция в `Pathfinding/`. В `Game/` таблица `Poe2Offsets.cs` и чтение мира в [Poe2Live.cs](../src/POE2Radar.Core/Game/Poe2Live.cs). Ищи также `Poe2Live.*.cs` по функции (ItemInspection, ItemPanels, Rooms, Sekhemas, Battlefield, Recovery, DistantEntities).
- [Overlay/Program.cs](../src/POE2Radar.Overlay/Program.cs) → `Bootstrap.ResolveGameStateSlot` → [RadarApp.Run](../src/POE2Radar.Overlay/RadarApp.cs). `WorldLoop → WorldTick` собирает `WorldSnapshot`. `Tick` проверяет зону, рисует через `Overlay/OverlayRenderer.cs` и публикует `RadarState`.
  - [Pricing](../src/POE2Radar.Overlay/Pricing/) — `PriceBook` получает цены poe.ninja по лиге и кеширует их. `RareItemScorer` оценивает предметы по профилям. Расчёты обмена ищи в `Overlay/ExchangeGuide.cs`.
  - [Web/ApiServer.cs](../src/POE2Radar.Overlay/Web/ApiServer.cs) — панель `DashboardHtml.cs` с доступом из локальной сети на чтение, по умолчанию порт 7777. GET `/state`, `/entities` читают данные. POST `/api/settings`, `/api/nav` меняют настройки и навигацию оверлея только с localhost. Test → `/api/test/inventory`, `/api/test/stats` → [Poe2Live.Dashboard.cs](../src/POE2Radar.Core/Game/Poe2Live.Dashboard.cs).
- [Research/Program.cs](../src/POE2Radar.Research/Program.cs) — диспетчер диагностических флагов. `--devtree` → `RunDevTree` → [DevTreeServer](../src/POE2Radar.Research/DevTree/DevTreeServer.cs) и `DevTreeHtml.cs`. Отдельный обозреватель, порт 7778 по умолчанию.
- [MarketAndAtlas/Program.cs](../tests/MarketAndAtlas/Program.cs) — офлайн-регрессии с `Check` для обмена, Atlas, цен, навигации и других функций. Команды в [AGENTS.md](../AGENTS.md).

Справка по [восстановлению после патча](../docs/poe2-1.0-recovery.md) и [данным кампании](../docs/campaign-data-pipeline.md).
- [Recover.cmd](../Recover.cmd) → VerifyProfile → Research/ProfileRecovery → Core/Game/RecoveryLayout и Poe2Live.Profile. Статический контроль чтений в tests/MarketAndAtlas/MemoryGuard.cs.
