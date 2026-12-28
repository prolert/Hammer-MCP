# Мастерская Source 1 · Preview 9

[English / полный справочник](workshop.md) · [Подключение и быстрый старт](mappers.md#ru).

## Сеанс без перезапуска Hammer

В локальном CLI `--stdio --auto` вызовите `editor_session(action="list")`. Для `action="select"` передайте `pid`, точную строку `started` и полный `expectedMap` из списка. Меняется цель MCP: Hammer не запускается заново, окно не восстанавливается, карта не переоткрывается. `remember=true` требует явного разрешения пользователя и сохраняет предпочтение установки/карты для будущих Auto-сеансов из этой папки CLI. `forget` удаляет предпочтение. Неоднозначные совпадения не выбираются автоматически. Файловый режим `--vmf` по-прежнему привязан к одному входу.

Если после перезапуска MCP запомненная карта находится на неактивной вкладке, вызовите `action="locate"` с `pid`, `started` и текущим `expectedMap` из списка; при null карту не передавайте. Затем через `editor_document` осмотрите вкладки и активируйте запомненный путь. Locate не загружает файл и не меняет предпочтение; правки карты блокируются до активации нужной вкладки. `remember` здесь не передаётся.

`editor_document(action="inspect")` показывает вкладки текущего PID. `activate` с полным `path` включает уже открытую VMF, `open` однократно вызывает обычный File Open для существующего файла. Инструмент не сохраняет и не закрывает вкладки, не использует буфер обмена и не отменяет чужие диалоги. Для Open по умолчанию нужно активное несвёрнутое окно. `allowDialog=true` разрешает обычный диалог в фоне/свёрнутом редакторе; Windows может его активировать. `timeoutMs` — 500–30000, по умолчанию 15000. После таймаута или отмены Open может оставаться незавершённым: сначала осмотрите редактор, не повторяйте автоматически. Adapter и shell channel для этих операций не нужны.

```json
{"name":"editor_session","arguments":{"action":"select","pid":1234,"started":"<точная строка из list>","expectedMap":"C:/maps/demo.vmf"}}
{"name":"editor_document","arguments":{"action":"activate","path":"C:/maps/second.vmf"}}
```

После смены PID/вкладки перепроверьте `hammer_status`, путь и capability flags. Старые ревизии, индексы и кадры не переносите в другую карту.

`adapter_refresh(userRequested=true,expectedVersion?:"...")` используется только по явной просьбе пользователя после развёртывания нового native adapter рядом с сервером. Auto, отсутствие других активных инструментов и ожидающих подтверждений обязательны. Проверяются unload, native bye и новый Hello того же процесса/сборки. Чужое подключение не отбирается, принудительной выгрузки и переоткрытия карты нет. Обновляется DLL адаптера, а не работающий C# MCP-сервер; новые серверные инструменты таким способом не подгружаются.

### Восстановление закрытого редактора

Сначала выберите нужную открытую карту через `editor_session(action="select",...,remember=true)`. После закрытия Hammer++ действие `restore` использует запомненные полный путь VMF и установку редактора. Передайте точный `expectedMap` и уникальный `configName` из этой установки.

```json
{"name":"editor_session","arguments":{"action":"restore","expectedMap":"C:/maps/demo.vmf","configName":"Momentum Mod - Tools++","preview":true}}
```

Проверьте `wouldLaunch`, `existingPid`, установку и профиль, затем повторите с `preview=false`. Уже открытый подходящий проект используется повторно. Другая вкладка, неоднозначные процессы и окно восстановления требуют проверки через `editor_session`/`editor_document`. Запуск ожидает загрузку до 60 секунд и один раз выбирает штатный диалог конфигурации.

`autoStart=true` вместе с проверенным commit включает одну попытку восстановления при каждом будущем запуске локального CLI `--stdio --auto`. Запоминаются профиль и SHA редактора. После замены EXE потребуется новое включение. `autoStart=false` отключает это поведение. Если закрыть Hammer при работающем MCP, редактор останется закрытым до явного restore или нового запуска CLI.

```json
{"name":"editor_session","arguments":{"action":"restore","expectedMap":"C:/maps/demo.vmf","configName":"Momentum Mod - Tools++","autoStart":true,"preview":false}}
```

Hammer запускается на текущем рабочем столе CLI. Для скрытых тестов CLI тоже должен работать на отдельном невидимом столе. После восстановления перепроверьте `hammer_status`, полный путь и native capabilities.

## Сборка Tools++

`toolsplus_compile(configName?,resourcesDirectory?,preview=true,timeoutMinutes=10,strata=false,noVirtualMesh=null)` использует три настроенных компилятора выбранного game config. Все EXE должны быть одной семьёй `vbsp++`/`vvis++`/`vrad++` в одной папке. Full HDR запускает VBSP++, полный VVIS++, затем VRAD++ `-hdr`. Momentum wrappers сами выбирают GameDir из `paths.txt`, включают Strata и проверяют совместимость VIS. Для обычных компиляторов формат выбирает `strata=true`.

Если `noVirtualMesh` не задан, Momentum VBSP++ получает `-novirtualmesh`, чтобы обойти путь virtual physics дисплейсментов, вызвавший сбой в локальном тесте движка. Параметр относится только к VBSP++. Для остальных семейств он по умолчанию выключен. Явное `noVirtualMesh=true` или `false` выбирает нужное поведение. Отключение virtual mesh может увеличить объём физики и BSP. Выбранные аргументы видны в preview.

```json
{"name":"toolsplus_compile","arguments":{"configName":"Momentum Mod - Tools++","resourcesDirectory":"C:/maps/compile-resources","preview":true}}
{"name":"toolsplus_compile","arguments":{"configName":"Momentum Mod - Tools++","resourcesDirectory":"C:/maps/compile-resources","preview":false,"timeoutMinutes":10}}
```

Preview показывает EXE, аргументы, реальный GameDir и ресурсы. Commit создаёт отдельную папку `TEMP/Hammer-MCP/ToolsPlus/<UUID>` с копией сохранённой VMF, BSP, тремя логами и `build-report.json`. Возвращаются `result.CopiedMap`, `result.BspPath`, `result.BspHash`, `result.SourceHash`, `result.ReportPath` и `LogPath` каждой стадии. Лимит `timeoutMinutes` — 1–120 на стадию.

Единственный основной FGD из выбранной конфигурации копируется в собственный каталог под именем GameData из реального `gameinfo.txt`, включая ограниченное дерево относительных `@include`. Явный подходящий FGD из `resourcesDirectory` имеет приоритет. Там же можно разместить `lights.rad` и другие ресурсы сборки. Плохой FGD, утечка, отсутствующий результат или неверный BSP/VIS/HDR дают ошибку даже при exit code 0. Предупреждения остаются в отчёте.

Компилируется сохранённый файл. Сначала сохраните нужные правки из редактора. Для отдельной копии нужны уже collapsed `func_instance`. Смена выбранной карты останавливает оставшиеся стадии. BSP остаётся в новой папке и может быть передан игровому тесту.

## Кадр → объект → preview → правка

1. Получите `viewport_live(source="editor")`; проверьте `actualViewport` и `source`. Этот D3D9-режим поддерживает свёрнутый редактор только на проверенном профиле. `source="gpu"` — отдельный Windows Graphics Capture, которому нужно несвёрнутое окно; программный fallback помечается отдельно.
2. Используйте `projectionId` кадра и `screenX/screenY` от 0 до 1 с началом слева сверху. `hammer_pick(liveScene=true)` читает браши/terrain, `model_pick_live` — модели.
3. Прочитайте актуальную сцену/параметры, просмотрите preview, затем примените тот же проверенный `revision` с `preview=false`. Изменившаяся сцена требует нового preview.
4. Получите новый кадр/ревизию. После создания, Undo/Redo или замены брашей прочитайте реальные ID заново. Сохранение карты — отдельное действие.

```json
{"name":"model_pick_live","arguments":{"projectionId":"<из editor frame>","screenX":0.3,"screenY":0.4}}
```

`model_pick_live` загружает реальные MDL/VVD/VTX LOD0 с текущими position/angles/scale/body. `configName` выбирает assets игры. По умолчанию: `maxDistance=32768`, `checkBrushOcclusion=true`, `includeHidden=false`, `maxTriangles=250000`, `limit=8`. Пределы: 262144 HU, 1000000 треугольников и 1–32 кандидата. Смотрите `hit.entityId`, `status`, `complete`, `nearestVerified`, `candidates`, `CoincidentIds` и warnings. Ближний браш/terrain или совпавшие модели дают `hit=null`; недостающие assets — partial/unknown, без подстановки bounding box. Выделение инструмент не меняет.

Проекция относится к кадру, геометрия — к текущей сцене той же карты. Старое состояние изображения не воспроизводится. Используется первая последовательность/кадр модели; alpha, skin, animation, LOD и фильтры Hammer могут отличаться от изображения. Геометрическое перекрытие считает также tool/transparent faces.

## Прямые действия и ограничения

| Инструмент | Контракт |
| --- | --- |
| `workshop_apply(revision,edit,preview=true)` | Видимые обычные world brushes и поддерживаемые правки существующих сущностей. Native commit проверяется и даёт один Undo; reserved keys и displacement требуют других операций |
| `material_live` | `inspect`, затем `replace`/`align` с явными `sideIds` и `revision`. Только обычные видимые world faces без displacement; capability `nativeMaterials` для commit |
| `autoclip_live(revision,propIds?,brushIds?,preview=true)` | PLAYERCLIP по реальным PHY-частям/явному mesh fallback. `sliceHeight`, `padding`, `precision`, `maxBrushes=256`; commit добавляет новые solids, исходные объекты сохраняются |
| `prefab_live` | Brush-only copies из `brushIds` либо `prefabPath`; file commit требует `expectedPrefabHash`. Новые ID назначает Hammer, grouping/custom metadata полностью не переносятся |
| `prefab_complex_live` | Полный preview префаба; native commit только ungrouped world brushes + point entities/I/O при `nativePointInsert` и успешном preflight |
| `visgroup_live(name?,shown?,revision?,preview=true)` | User-tree manual leaf visibility. Для записи нужна filter revision; восстановление через `previousShown` и новую ревизию. Не Auto groups и не гарантированный Ctrl+Z |
| `visgroup_membership_live(brushId,name,create=false,revision?,preview=true,selectBrush=false)` | Добавление одного уже выделенного видимого world brush; сохраняет другие членства. `create=true` создаёт новую root group. UI должен быть несвёрнут; commit проверяется двумя временными экспортами, preview экспортов не делает |

`selectBrush=true` явно разрешает Go To Brush ID и возможное движение камеры. Членство VisGroup не обещает единый Undo. На `mode=inspect` остановитесь и проверьте результат/историю, не повторяйте и не отменяйте автоматически. Native операции не создают резервную VMF; обычные file tools продолжают создавать отдельные копии через `preview=false`, `outputPath`, `expectedHash`. Scene revision, filter revision, projection ID и saved sourceHash — разные токены.

## Прямые ручные VisGroup

При `hammer_status.adapter.nativeVisgroups=true` инструмент `visgroup_native` читает полное дерево ручных групп и меняет их через адаптер. Доступны вложенные, скрытые и находящиеся вне видимой панели членства. Сначала прочитайте список с актуальной групповой `revision`, затем проверьте явную операцию и повторите её с `preview=false`.

```json
{"name":"visgroup_native","arguments":{"includeMembers":true}}
{"name":"visgroup_native","arguments":{"revision":"<group revision>","edit":{"action":"create","name":"Gameplay","parentId":0},"preview":true}}
{"name":"visgroup_native","arguments":{"revision":"<та же group revision>","edit":{"action":"create","name":"Gameplay","parentId":0},"preview":false}}
```

После создания возьмите `createdGroupId` и перечитайте дерево перед назначением объектов.

| `edit.action` | Поля | Действие |
| --- | --- | --- |
| `create` | `name`, необязательный `parentId` | Новая группа. `parentId=0` означает корень |
| `rename` | `groupId`, `name` | Новое имя одной группы |
| `parent` | `groupId`, `parentId` | Перенос в другую ветку дерева |
| `visible` | `groupId`, `shown` | Видимость непустой группы и её потомков |
| `assign`, `remove` | `groupId`, явные `brushIds`/`entityIds` | Добавление или удаление членства этих объектов |
| `delete` | `groupId` | Удаление одной листовой группы с сохранением объектов |

```json
{"name":"visgroup_native","arguments":{"revision":"<свежая group revision>","edit":{"action":"assign","groupId":500,"brushIds":[110],"entityIds":[200]},"preview":true}}
```

Новые имена содержат 1–127 печатных ASCII-символов без кавычек, имя `Auto` зарезервировано. Существующие Unicode-имена читаются и адресуются по ID. Автоматические VisGroup остаются вне этого API. Операции выполняются без диалогов, команд выделения и экспортов VMF. Карта остаётся несохранённой. Скрытие может снять выделение через штатное обновление видимости. Для метаданных групп единый Undo не гарантируется. Если нужно вернуть изменение, перечитайте состояние и используйте обратную операцию. `mode=inspect` требует осмотра документа.

## Обновление индекса после ручных правок

`spatial_updates(action="start",intervalMs=500,includeHidden=false)` наблюдает текущий native документ и заранее готовит BVH после изменений геометрии/terrain. Наблюдатель привязан к PID, времени старта процесса, MDI-вкладке и полному пути VMF. Интервал — 100–5000 мс.

```json
{"name":"spatial_updates","arguments":{"action":"start","intervalMs":500,"includeHidden":false}}
{"name":"spatial_updates","arguments":{"action":"status"}}
{"name":"spatial_updates","arguments":{"action":"stop"}}
```

`stop` дожидается текущего чтения. Во время других операций MCP, паузы, отключения адаптера или смены документа наблюдение приостанавливается. На крупных картах перестроение использует CPU. Статус `waiting`/`error` описывает прошлое наблюдение, поэтому ревизию для запроса получайте через `spatial_query`, `spatial_raycast` или `scene_live`.

Обычные spatial-запросы по-прежнему один раз синхронизируют редактор и используют прогретый индекс только при точном совпадении ревизии и `includeHidden`. Явный `reuseRevision=true` сохраняет значение исторического снимка. Отключайте наблюдение, если индекс больше не нужен.

## Сложный префаб: полный preview и native subset

Сигнатура `prefab_complex_live(revision,prefabPath,nameSpace,anchor?,position?,expectedPrefabHash?,expectedPreviewHash?,includeVmf=false,preview=true,editorPaste=false,allowClipboardOverwrite=false,configName?)`. `prefabPath` — абсолютная локальная VMF. Исходный файл и канонический preview ограничены 2 MiB каждый. `anchor` и `position` по умолчанию `[0,0,0]`. Перенос `position-anchor` сохраняет фазу UV. Поддерживаемые внутренние target/I/O/parent references получают namespace и проверяются против имён текущей карты. Полный preview сохраняет поддерживаемые world brushes, point entities/I/O, editor groups и manual VisGroups. Возвращаются manifest, `prefabHash` исходных bytes, `previewHash` канонического UTF-8 фрагмента и, при `includeVmf=true`, сам `previewVmf`.

```json
{"name":"prefab_complex_live","arguments":{"revision":"<scene revision>","prefabPath":"C:/maps/prefabs/gate.vmf","nameSpace":"gate1","position":[500,0,0],"includeVmf":true,"preview":true}}
```

Для обычного native commit нужны `liveCommitAvailable=true`, успешный preflight и `hammer_status.adapter.nativePointInsert=true`. Допускаются **видимые ungrouped ordinary world brushes + point entities с поддерживаемыми I/O/parent links**, всего 1–256 новых объектов. Группы и расширенные метаданные требуют явного editor-маршрута ниже. Hidden objects, brush entities, displacements, instances, scripts и неподдерживаемые/внешние зависимости отклоняются. Native поля — ограниченный printable ASCII без кавычек, координаты ±65536 HU. У point entity до 64 атрибутов и 128 outputs.

```json
{"name":"prefab_complex_live","arguments":{"revision":"<та же проверенная revision>","prefabPath":"C:/maps/prefabs/gate.vmf","nameSpace":"gate1","position":[500,0,0],"expectedPrefabHash":"<prefabHash>","expectedPreviewHash":"<previewHash>","preview":false}}
```

Повторите те же проверенные параметры с **обоими** hash и ревизией. Файл остаётся заблокированным во время подготовки/dispatch. Native-вставка использует один Undo и возвращает реальные brush/entity IDs в `result`; ID preview — placeholders. Буфер обмена, переоткрытие/замена карты и запись копии не используются, карта остаётся несохранённой. При `mode=inspect` или несовпадении после dispatch проверьте карту/Undo, не повторяйте автоматически. Если доступен только полный preview, причины находятся в `report.CommitBlockers`.

### Вставка с сохранением групп через редактор

Для поддерживаемого группированного префаба укажите `editorPaste=true` в preview и commit. Нужны совпавший native-scene адаптер и несвёрнутое окно Hammer++. Commit дополнительно требует `allowClipboardOverwrite=true`, разрешающий заменить объекты во внутреннем буфере Hammer++. При команде Copy инструмент блокирует запись в системный буфер обмена без чтения его содержимого. Если буфер уже занят, операция прерывается до копирования.

```json
{"name":"prefab_complex_live","arguments":{"revision":"<scene revision>","prefabPath":"C:/maps/prefabs/gate.vmf","nameSpace":"gate1","position":[500,0,0],"editorPaste":true,"configName":"Momentum Mod - Tools++","preview":true}}
{"name":"prefab_complex_live","arguments":{"revision":"<та же scene revision>","prefabPath":"C:/maps/prefabs/gate.vmf","nameSpace":"gate1","position":[500,0,0],"editorPaste":true,"configName":"Momentum Mod - Tools++","expectedPrefabHash":"<prefabHash>","expectedPreviewHash":"<previewHash>","allowClipboardOverwrite":true,"preview":false}}
```

Маршрут открывает собственную временную вкладку с префабом, проверяет загруженные данные, выполняет Copy и одну Paste Special на прежнее место. Экспорты целевого документа проверяют сохранность исходных объектов, вложенных editor groups, ручных VisGroup, членства, side data и I/O. Закрывается только собственная чистая исходная вкладка. Verification возвращает реальные ID новых объектов, карта остаётся несохранённой.

Скрытые объекты и источники с отключённой видимостью отклоняются. `configName` позволяет проверить UV-сдвиги с учётом настоящих размеров VTF и целых периодов текстуры. Hammer может распространить цвет верхней группы на потомков. Это отражается в `normalizations` и warning, при этом корневые цвета и иерархия проверяются. Если `UndoSteps` не указан, отдельно проверьте историю. На `mode=inspect` сначала осмотрите результат.

## Запуск и проверка карты в игре

`playtest_run` принимает явный BSP и выбранную конфигурацию Source 1 с `momentum.exe`, `hl2.exe`, `portal2.exe` или `garrysmod.exe`. Для Momentum реальный GameDir определяется по настроенному EXE. Уже работающая игра с таким же именем процесса блокирует новый запуск.

```json
{"name":"playtest_run","arguments":{"bspPath":"<result.BspPath из toolsplus_compile>","configName":"Momentum Mod - Tools++","hiddenDesktop":true,"closeAfterCapture":false,"preview":true}}
{"name":"playtest_run","arguments":{"bspPath":"<проверенный BSP>","configName":"Momentum Mod - Tools++","expectedBspSha256":"<plan.SourceSha256 из preview>","hiddenDesktop":true,"closeAfterCapture":false,"preview":false}}
{"name":"playtest_observe","arguments":{"runId":"<runId>","timeoutSeconds":30}}
```

Commit создаёт уникальные `hmcp_*` map/cfg. `hiddenDesktop=true` по умолчанию запускает игру на отдельном невидимом рабочем столе. Обычный запуск может требовать Steam/логин и выполнять пользовательские startup-скрипты. Игра использует CPU/GPU. `width=1280` допускает 320–1920, `height=720` — 240–1080.

`playtest_observe` ждёт 1–60 секунд, проверяет PID/время старта/EXE, SHA установленной тестовой BSP и настоящий ответ `status` между свежими маркерами. Затем возвращает `getpos`, диагностику и свежий JPEG. `mode=pending` разрешает следующее наблюдение того же runId. `mode=captured` подтверждает загруженную уникальную карту и снимок. Проходимость и коллизии оценивайте по фактическим координатам и изображениям.

Для нескольких проверок оставьте `closeAfterCapture=false`. `playtest_control(action="position")` требует вместе `position=[x,y,z]` и `angles=[pitch,yaw,roll]`, использует штатные cheat-команды и ставит следующий кадр в очередь. `action="move"` принимает `forward`, `back`, `moveleft`, `moveright`, `jump`, `duck` на 0,05–3 секунды, по умолчанию 0,5. После интервала команда отпускается, включая обработку отмены. Используется реальное время.

```json
{"name":"playtest_control","arguments":{"runId":"<runId>","action":"position","position":[128,256,64],"angles":[0,90,0]}}
{"name":"playtest_observe","arguments":{"runId":"<runId>"}}
{"name":"playtest_control","arguments":{"runId":"<runId>","action":"move","direction":"forward","seconds":0.5}}
{"name":"playtest_observe","arguments":{"runId":"<runId>"}}
{"name":"playtest_control","arguments":{"runId":"<runId>","action":"close"}}
```

`capture` заказывает новый кадр, `close` просит штатный выход, `cleanup` очищает завершившийся собственный прогон. При `closeAfterCapture=true` успешное наблюдение автоматически просит выход. Временные файлы и настройки движка восстанавливаются после подтверждённого завершения игры. Снимки, логи, снимки настроек и manifest сохраняются в `LocalApplicationData/Hammer-MCP/Playtest/runs/<runId>`. После прерывания или конфликта проверьте manifest и отчёт cleanup. Управление runId доступно в том процессе MCP, который запустил прогон.

## Проверка игрового запуска

`playtest_report(consoleText?:...,consoleFile?:...,screenshot?:...,configName?:...,limit=50,maxPositions=32)` доступен также с `--vmf` и в Basic. Он импортирует текст console/condump либо один `.log`/`.txt` файл внутри GameDir. Не передавайте одновременно `consoleText` и `consoleFile`. Явный PNG/JPEG читается из GameDir/screenshots; для файлов нужна конфигурация игры.

```json
{"name":"playtest_report","arguments":{"consoleFile":"console.log","screenshot":"demo_test.jpg","limit":50}}
```

Отчёт показывает последнюю распознанную секцию карты, диагностику, буквальные `setpos`/`setang` и отдельные timestamps локального/развёрнутого/настроенного BSP. Пределы: хвост лога 256 KiB, вставленный текст 1048576 символов, 1–200 findings, 1–256 positions, скриншот 8 MiB/64M pixels. Инструмент не запускает игру/компилятор, не выполняет команды, не выводит camera/FOV из скриншота и не сохраняет артефакты. Имя карты и timestamps не доказывают загруженный BSP или успешные движение/коллизии. Для компилятора используйте `compile_log`; ракурс для `scene_compare_game` сопоставляйте отдельно.
