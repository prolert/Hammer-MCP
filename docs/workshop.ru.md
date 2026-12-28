# Мастерская Source 1 · Preview 8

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

## Сложный префаб: полный preview и native subset

Сигнатура: `prefab_complex_live(revision,prefabPath,nameSpace,anchor?,position?,expectedPrefabHash?,expectedPreviewHash?,includeVmf=false,preview=true)`. `prefabPath` — абсолютная локальная VMF; исходный файл и канонический preview ограничены 2 MiB каждый. `anchor` и `position` по умолчанию `[0,0,0]`; перенос `position-anchor` сохраняет фазу UV. Поддерживаемые внутренние target/I/O/parent references получают namespace и проверяются против имён текущей карты. Полный preview сохраняет поддерживаемые world brushes, point entities/I/O, editor groups и manual VisGroups. Возвращаются manifest, `prefabHash` исходных bytes, `previewHash` канонического UTF-8 фрагмента и, при `includeVmf=true`, сам `previewVmf`.

```json
{"name":"prefab_complex_live","arguments":{"revision":"<scene revision>","prefabPath":"C:/maps/prefabs/gate.vmf","nameSpace":"gate1","position":[500,0,0],"includeVmf":true,"preview":true}}
```

Для commit нужны `liveCommitAvailable=true`, успешный native preflight и `hammer_status.adapter.nativePointInsert=true`. Допускаются только **видимые ungrouped ordinary world brushes + point entities с поддерживаемыми I/O/parent links**, всего 1–256 новых объектов. Groups/VisGroups, hidden objects, custom editor/side metadata и нестандартные side rotation/lightmap/smoothing (defaults 0/16/0) остаются preview-only: данные не удаляются ради вставки. Brush entities, displacements, instances, scripts и неподдерживаемые/внешние зависимости отклоняются. Native поля — ограниченный printable ASCII без кавычек, координаты ±65536 HU; у point entity до 64 атрибутов и 128 outputs.

```json
{"name":"prefab_complex_live","arguments":{"revision":"<та же проверенная revision>","prefabPath":"C:/maps/prefabs/gate.vmf","nameSpace":"gate1","position":[500,0,0],"expectedPrefabHash":"<prefabHash>","expectedPreviewHash":"<previewHash>","preview":false}}
```

Повторите те же проверенные параметры с **обоими** hash и ревизией. Файл остаётся заблокированным во время подготовки/dispatch. Native-вставка использует один Undo и возвращает реальные brush/entity IDs в `result`; ID preview — placeholders. Буфер обмена, переоткрытие/замена карты и запись копии не используются, карта остаётся несохранённой. При `mode=inspect` или несовпадении после dispatch проверьте карту/Undo, не повторяйте автоматически. Если доступен только полный preview, причины находятся в `report.CommitBlockers`.

## Проверка игрового запуска

`playtest_report(consoleText?:...,consoleFile?:...,screenshot?:...,configName?:...,limit=50,maxPositions=32)` доступен также с `--vmf` и в Basic. Он импортирует текст console/condump либо один `.log`/`.txt` файл внутри GameDir. Не передавайте одновременно `consoleText` и `consoleFile`. Явный PNG/JPEG читается из GameDir/screenshots; для файлов нужна конфигурация игры.

```json
{"name":"playtest_report","arguments":{"consoleFile":"console.log","screenshot":"demo_test.jpg","limit":50}}
```

Отчёт показывает последнюю распознанную секцию карты, диагностику, буквальные `setpos`/`setang` и отдельные timestamps локального/развёрнутого/настроенного BSP. Пределы: хвост лога 256 KiB, вставленный текст 1048576 символов, 1–200 findings, 1–256 positions, скриншот 8 MiB/64M pixels. Инструмент не запускает игру/компилятор, не выполняет команды, не выводит camera/FOV из скриншота и не сохраняет артефакты. Имя карты и timestamps не доказывают загруженный BSP или успешные движение/коллизии. Для компилятора используйте `compile_log`; ракурс для `scene_compare_game` сопоставляйте отдельно.
