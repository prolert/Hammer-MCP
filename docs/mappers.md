# Terrain & Vision for Source 1

[Windows downloads](https://github.com/prolert/Hammer-MCP/releases) · [Русский](#ru) · [Live editing and recovery](terrain-vision.md)

## Try a map in five minutes

1. Download the Windows x64 ZIP (x86 for 32-bit Windows). Extract the entire folder to a writable location. No SDK, Hammer installation, particular mod or personal project is required for file mode.
2. In an MCP client that starts local stdio servers, use the example below. Change both paths to match the extracted directory. The client starts the CLI and keeps the session alive.
3. Ask the agent to read the map, raise a hill 95 units at [96,96,0] on side 45, preview sides 45 and 52, check the seam and save a separate copy. Verify the result in your own Hammer configuration.
4. Replace the sample path with your saved Source 1 VMF and restart that MCP server. Ask for `terrain_inspect` first. Every map has its own IDs, positions and materials.

```json
{
  "mcpServers": {
    "hammer": {
      "command": "C:/Tools/Hammer-MCP/hammer-mcp-cli.exe",
      "args": ["--stdio", "--vmf", "C:/Tools/Hammer-MCP/samples/terrain-lab.vmf"]
    }
  }
}
```

For clients using TOML, including Codex, use the equivalent entry below. Choose one configuration format.

```toml
[mcp_servers.hammer]
command = "C:/Tools/Hammer-MCP/hammer-mcp-cli.exe"
args = ["--stdio", "--vmf", "C:/Tools/Hammer-MCP/samples/terrain-lab.vmf"]
```

![Two displacement grids before and after a 95 HU sculpt](media/terrain-lab.png)

## Choose a connection

| CLI arguments | Behavior |
| --- | --- |
| `--stdio --vmf "D:/maps/my_map.vmf" --mode Basic` | Read-only map inspection, rendering, seam checks and routes. |
| `--stdio --vmf "D:/maps/my_map.vmf"` | Staging, validation, undo and copy generation without touching the editor or clipboard. The original remains the session input. Each output gets a unique filename under `generated/` next to it. |
| Add `--game-dir "D:/Games/MyGame/my_mod"` to either file mode | Resolve materials and models through the specified mod's `gameinfo.txt`. A game path is optional for geometry previews. |
| `--stdio --auto` or `--stdio --pid 1234` | Attach to a local editor. Check `hammer_status`, the full path, shell channel and active document. If multiple editors run, supply the correct PID. |
| Add `--adapter` to an editor connection | Opt into the bundled native adapter on supported standalone builds for live camera and selection reads. Native terrain requires Auto mode on the exact build below. Keep the matching native folder. |

File mode binds one local input at launch. It rejects HTTP and editor flags. `hammer_status` then returns `mode=File`, `running=false`, and the selected VMF path. The file format for terrain is Source 1 VMF with quadrilateral displacement powers 2–4. Source 2 VMAP and GoldSrc maps use different formats. Legacy 8-bit VMF bytes outside edited rows are preserved. Non-UTF-8 labels may display incorrectly.

**Preview 8: keep Hammer running.** In local `--stdio --auto`, list/select the editor with `editor_session` using `pid`, exact `started` and `expectedMap` from its list. `editor_document` inspects tabs, activates an exact full VMF path or explicitly opens one existing VMF through File Open. It does not save/close tabs. Open normally needs a foreground, non-minimized editor; `allowDialog:true` permits the normal dialog in the background and can let Windows activate it. After timeout or an unexpected dialog, inspect before retrying. Recheck `hammer_status` and refresh scene/frame IDs after changing target/tab. Only explicit `remember:true` stores a startup preference. `adapter_refresh(userRequested:true)` can reload this server's deployed native adapter without reopening the map, but cannot update the running MCP server executable. [Details](workshop.md#keep-the-editor-session-open).

For a remembered map on an inactive tab after MCP restarts, use `editor_session(action="locate")` with the listed `pid`, `started` and current `expectedMap` (omit null), then `editor_document` to inspect/activate the remembered path. Locate leaves files/preferences alone; map tools wait until the intended tab is active.

## Paint directly in Hammer++

Connect to a saved disposable copy of `samples/terrain-lab.vmf` with `--stdio --pid 1234 --adapter` in Auto mode. Use the actual editor PID. Run `hammer_status` and check the full VMF path and `adapter.nativeTerrain=true`. The current integration targets standalone Hammer++ 8873 x64 (`hpp-gmod-8873-x64`). If the editor already has an older adapter loaded, disconnect it from the MCP menu and reconnect with the matching build when it is safe to do so.

Try asking the agent to read the live grids, raise the center of side 45 by 16 units and add 64 alpha at the center of side 52 in one native batch. Both centers are row 4, column 4. Verify the IDs and leave the map unsaved. On success Ctrl+Z undoes both changes. Try [the exact calls](native-terrain.md) or [a staged preview](terrain-vision.md#5-apply). If the editor reports `inspect`, stop and review the map and its history.

## See unsaved changes

When `hammer_status.adapter.liveScene` is true in Auto mode, try this on your own map or the sample.

1. Inspect `scene_live` with `{"center":[96,96,0],"radius":64}`. Use `scene_watch` with its revision and `timeoutMs=0` for one comparison. For pending draft strokes use `terrain_preview`.
2. Call `scene_render` with `{"liveScene":true,"models":false,"textures":false}` for a quick view from the editor camera, even while minimized. The software camera uses the requested aspect and horizontal FOV. Add an explicit eye and target to see another angle.
3. Pass the render ID to `scene_pick` with a pixel or a list such as `{"renderId":"ID","pixels":[[480,320],[500,320]]}` at the default resolution. Use `hammer_pick` with `{"liveScene":true,"layers":8}` to check for overlapping clip and visible surfaces. `selection_inspect` accepts `liveScene=true` to check actual object IDs.

See [live scene](native-terrain.md#live-scene) for scope and measurements.

For a real frame on the verified Hammer++ D3D9 profile, use `viewport_live(source="editor")` even while minimized. Check `actualViewport` and `source`. Use the optional `projectionId` for `hammer_pick(liveScene=true)` with normalized coordinates. Recheck the live scene after an edit. For repeatable before/after views use `camera_tour` with an editor baseline. The helper for `source="gpu"` uses Windows Graphics Capture and requires a non-minimized editor.

For models use `model_pick_live(projectionId,screenX,screenY)`, with coordinates 0–1 from the top left. It returns real mesh entity IDs and brush/terrain occlusion, without changing selection. Check `hit`, `complete`, `nearestVerified`, ambiguity and asset warnings. The frame projection is tested against current geometry, not a replay of the captured scene. Then inspect `scene_live`, preview the intended edit, apply the same reviewed revision and capture again. `playtest_report` can import an explicit console/condump and screenshot from your game run, including in `--vmf`/Basic; it does not run the game or prove collision by itself.

## Work on brushes and entities

Check [the workshop guide](workshop.md) for examples. A native workshop requires `hammer_status.adapter.nativeWorkshop=true`. Inspect, preview and then commit with the same revision. Use `material_live` for ordinary world faces, `autoclip_live` for collision-based PLAYERCLIP and `prefab_live` for ordinary world brush copies. Other file generators and metadata editors can still require a saved-file copy. Review `map_actions` before continuing older work and validate saved object sets with `map_workset` and `liveScene=true`. These local files can contain map paths, IDs and coordinates. Set `HAMMER_MCP_DISABLE_ACTION_JOURNAL=1` before launch to disable automatic recording. Select `viewport_live` to see the current view, including the labeled geometry fallback when minimized.

`prefab_complex_live(revision,prefabPath,nameSpace,preview:true)` gives a complete complex preview. Only visible ungrouped world brushes + point entities/I/O can commit, after `nativePointInsert` capability and preflight succeed. Repeat the same parameters with `preview:false`, `expectedPrefabHash` and `expectedPreviewHash` from that preview. Groups/VisGroups and unsupported metadata remain preview-only; no clipboard/copy fallback is used. Use actual created IDs from `result` and inspect on `mode=inspect`.

## Tool groups

- **3D.** Call `scene_render` with `{"eye":[320,-80,258],"target":[180,96,10],"width":840,"height":480,"seams":true}`. Query pixel (420,240) with `scene_pick` and the latest `renderId`. Use `clipMin` and `clipMax` to cut through walls and `highlightIds` to inspect problem areas. Use `check_brush_overlaps`, `check_model_clipping` with assets, and `terrain_validate` to identify issues. These images show saved geometry. Lighting is directional, cuts are open and model materials are simplified. Check warnings for omitted objects and texture fallbacks.
- **Review.** `scene_tour` accepts 1–6 `views` of the same form as the camera above, each with `eye` and `target`. With `afterBuild=true` it samples visibility from a matching recent uncompressed BSP. It checks filename and timestamps. `scene_compare_game` returns the render with one explicitly named PNG/JPEG in the game's screenshots folder. Match camera and FOV yourself. It does not record a running game.
- **Faster drafts.** Call `terrain_batch` with the latest token and up to 128 `strokes` for one draft undo. Example strokes are shown below. `terrain_sync` refreshes the same source on request, preserving staged edits through unrelated changes. It reports conflicts on the same side. Rebased edits share a single draft undo. No continuous background editor exports occur.
- **Landscape.** `terrain_fit_road` takes an XYZ centerline, width and transition. `terrain_fit_prop` uses vertical rays against saved targets, a model or explicit triangles. `terrain_erosion` transfers height according to a talus angle. `terrain_auto_blend` uses slope, elevation and optional nearby points. `terrain_continuous_smooth` crosses previously sewn boundaries. Always review the preview and seam changes. The lab uses a developer grid material. Use a blend material in your map to see painted alpha in-game.
- **Props and collision.** `prop_scatter` places upright static models using a seed, slope limit and spacing. `terrain_detect_floating` samples bottom vertices. `clip_generate` extrudes convex XY hulls of props or explicit points into PLAYERCLIP prisms. The latter two generation operations (`prop_scatter` and `clip_generate`) default to preview. Set `preview=false` for a new VMF copy. Each reads the saved input. Restart with the resulting copy to chain file operations.
- **Traversal.** `player_route` and `clip_validate` accept foot positions in `waypoints`, for example `[[414,96,0],[620,96,0]]`. Tune the hull, step height, gravity, jump segments and visibility targets for your game. Static collision estimates omit prop physics, dynamic obstacles and game-specific movement. Verify the compiled level in-game.
- **Map memory.** `map_index` with `action="scan"` builds the index. Use `query` for radius, elevation and layers, `delta` after external saves and `history` for a key such as `side:45`. For cross-session state use `persist=true` on scan. `map_memory` stores regions, notes and intentional intersections when explicitly given `persist=true` and `expectedRevision`. Persistence is local under `%LOCALAPPDATA%/Hammer-MCP/MapMemory/v1`, separated by full path. The history contains change metadata only.

```json
{
  "token": "replace-with-current-token",
  "strokes": [
    {"mode":"raise","amount":95,"sideIds":[45],"center":[96,96,0],"radius":212},
    {"mode":"alpha","amount":217,"sideIds":[45],"center":[96,96,0],"radius":212}
  ]
}
```

## <a id="ru"></a>Быстрый старт

**Для любой карты Source 1.** [Preview 8 по-русски](workshop.ru.md); [полный справочник](workshop.md) содержит остальные примеры и ограничения.

- Без перезапуска Hammer в локальном `--stdio --auto` вызовите `editor_session(action="list")`, затем `select` с `pid`, точным `started` и полным `expectedMap` из списка. `remember:true` сохраняет предпочтение только с явного разрешения пользователя; `forget` удаляет его.
- Если после перезапуска MCP запомненная карта осталась неактивной вкладкой, используйте `locate` с `pid`, `started` и текущим `expectedMap` из списка (null не передавайте), затем `editor_document` для активации запомненного пути. Файлы и предпочтение не меняются; правки ждут нужную вкладку.
- `editor_document` читает вкладки (`inspect`), активирует точный путь (`activate`) или один раз открывает существующую VMF обычным File Open (`open`). Вкладки не сохраняются и не закрываются. По умолчанию для Open нужно активное несвёрнутое окно; `allowDialog:true` разрешает обычный диалог в фоне, который Windows может активировать. При таймауте/неожиданном диалоге сначала осмотрите состояние. После смены вкладки/PID перепроверьте `hammer_status` и получите свежие ревизии и кадр.
- `adapter_refresh(userRequested=true)` по явной просьбе пользователя перезагружает принадлежащий серверу native adapter в том же Hammer после развёртывания новых файлов. Карта не переоткрывается. Работающий C# MCP-сервер этой командой не обновляется.

- В Hammer++ проверьте `hammer_status`, путь карты и `adapter.nativeWorkshop=true`. Начните с `workshop_inspect(brushId)`. Возьмите индексы вершин и `revision` из ответа. Передайте их в `workshop_apply` сначала с `preview=true`, затем с `preview=false`. Один Ctrl+Z отменяет весь пакет. Изменения остаются в редакторе до сохранения.
- Перемещение вершин и рёбер сохраняет ID. Разрез и объединение заменяют браши и могут потерять членство в группах и данные граней. Снимите выделение. После Undo и Redo читайте ID заново. При ответе `inspect` остановитесь и проверьте историю.
- Команда `viewport_live` показывает кадр или строит вид из текущей камеры по живой геометрии. При свёрнутом окне она не разворачивает Hammer++. Поле `actualViewport=false` означает программную визуализацию с приблизительной проекцией.
- Для многократных проверок используйте `spatial_query` и `spatial_raycast`. Параметр `reuseRevision=true` отключает проверку свежести снимка. Список связей даёт `entity_io`. Удаление и замена связей доступны в копии через `entity_batch_copy`.
- На проверенной сборке с D3D9 используйте `viewport_live(source="editor")`. Этот режим работает и при свёрнутом окне. Проверьте `actualViewport=true` и `source="editor_d3d9"`. Сохраните `projectionId` и вызовите `hammer_pick` с ним, `liveScene=true` и координатами от 0 до 1. Для сравнения ракурсов используйте `camera_tour` с `source="editor"`. Отдельный режим `source="gpu"` использует Windows Graphics Capture и требует развёрнутого окна.
- Для модели вызовите `model_pick_live(projectionId,screenX,screenY)` с координатами 0–1 от левого верхнего угла. Инструмент возвращает `hit.entityId`, кандидатов и перекрытие брашами/terrain, но не меняет выделение. При неполных assets, `partial`, неоднозначности или `hit:null` не считайте ID подтверждённым. Затем прочитайте сцену, проверьте preview, примените ту же ревизию и получите новый кадр.
- Для прямой работы есть `material_live` для граней обычных брашей мира, `prefab_live` для вставки их копий и `autoclip_live` для PLAYERCLIP по моделям. После проверки через `preview=true` передайте ту же ревизию и `preview=false`. Сохраняйте карту в Hammer++ отдельно.
- `prefab_complex_live(revision,prefabPath,nameSpace,preview=true)` готовит полный preview. Native commit требует `nativePointInsert`, успешный preflight и оба `expectedPrefabHash`/`expectedPreviewHash` того же preview. Вставляются только видимые ungrouped world brushes + point entities/I/O. Groups/VisGroups и неподдерживаемые metadata остаются preview-only; clipboard/copy fallback нет. Реальные созданные ID находятся в `result`.
- `map_actions` помнит историю по полному пути VMF. Записи включают ID и координаты. Переменная окружения `HAMMER_MCP_DISABLE_ACTION_JOURNAL=1` отключает новые записи. В `map_workset` можно запомнить, например, подход к воротам. Перед работой проверяйте этот набор с `liveScene=true`. Данные остаются в локальном профиле Windows.
- `visgroup_live` читает ручные группы и показывает или скрывает одну видимую строку без дочерних групп на вкладке User. Для возврата задайте `previousShown` с новой ревизией. На Ctrl+Z для фильтров рассчитывать нельзя.
- `visgroup_membership_live(brushId,name,create=false)` добавляет один уже выделенный видимый world brush в группу, сохраняя остальные членства. `create=true` создаёт новую корневую группу; `selectBrush=true` явно разрешает Go To Brush ID и возможное движение камеры. Preview ничего не экспортирует; commit использует два временных VMF-экспорта для проверки, не сохраняет открытую карту и не обещает единый Undo.
- `playtest_report` работает также с `--vmf` и в Basic: читает переданный console/condump и явно выбранный скриншот игры. Карта определяется по последней распознанной секции лога; timestamps разных BSP показываются отдельно. Инструмент не запускает игру/компиляцию, не выполняет консольные команды и не доказывает проверку коллизий.
- Браузер ресурсов, выравнивание текстур, префабы, VisGroups, генераторы и PLAYERCLIP доступны через `--vmf`. Для моделей и текстур добавьте `--game-dir` с папкой игры, где лежит gameinfo.txt. Правки на диске создают отдельный VMF, исходник остаётся на месте.

1. [Скачайте ZIP для Windows](https://github.com/prolert/Hammer-MCP/releases) и распакуйте в доступную для записи папку. Для обычной 64-битной Windows берите x64. Устанавливать .NET отдельно не нужно.
2. Выберите пример JSON или TOML в начале страницы. Замените оба пути своими. Клиент MCP запустит CLI и сохранит сеанс между запросами.
3. Попробуйте команду «На учебной карте подними холм на 95 единиц в точке [96,96,0] на грани 45. Покажи до и после вместе с гранью 52. Проверь шов и запиши отдельную копию».
4. Укажите свою сохранённую VMF в `--vmf` и перезапустите сервер. Получите ID граней через `terrain_inspect`. Для материалов и моделей можно добавить `--game-dir` с путём к папке мода, где лежит `gameinfo.txt`.

**Без редактора.** В файловом режиме `hammer_status` показывает `mode=File` и `running=false`. Это нормальное состояние. Результат появляется в папке `generated` рядом с исходной картой. Для продолжения с полученным файлом перезапустите сервер с путём к нему. Режим `--mode Basic` оставляет только чтение. Поддерживаются четырёхугольные дисплейсменты Source 1, power 2–4.

**В редакторе.** Для подключения к запущенному Hammer используйте `--stdio --auto`, при нескольких процессах укажите `--stdio --pid 1234` с нужным PID. Камера и выделение поддерживаемых версий Hammer++ доступны с отдельным флагом `--adapter`. Проверьте путь карты и режим перед правкой. При `copyOnly=true` доступна только сохранённая версия.

**Пакетная правка.** Для Hammer++ 8873 x64 (`hpp-gmod-8873-x64`) используйте Auto и `--adapter` из того же архива. В `hammer_status` проверьте PID, полный путь и `adapter.nativeTerrain=true`. Если уже загружен старый адаптер, отключите его через меню MCP и подключите новую версию, когда закончите текущую работу.

На копии учебной карты попросите «Прочитай сетки через terrain_live. На грани 45 подними центр на 16 единиц, а на 52 добавь в центре 64 альфы. Оба центра в строке 4 и столбце 4. Примени вместе через terrain_commit_batch, проверь ID и оставь карту несохранённой». [Вызовы и замеры](native-terrain.md).

При `mode=direct` весь пакет остаётся в открытой карте, его отменяет один Ctrl+Z. Для короткой серии правок в свёрнутом редакторе можно вызвать `terrain_live` с `boostSeconds=5`. На это время может вырасти нагрузка на процессор и видеокарту. При `copy` заберите отдельную VMF. При `inspect` остановитесь и проверьте историю Hammer++, повторять мазок опасно. Старый режим замены брашей через буфер обмена меняет ID и может добавить несколько шагов отмены.

**Открытая сцена в Hammer++.** В режиме Auto проверьте `hammer_status.adapter.liveScene=true`. На учебной карте вызовите `scene_live` с `{"center":[96,96,0],"radius":64}`. Передайте полученную ревизию в `scene_watch` с `timeoutMs=0`, чтобы узнать, что изменилось. Фильтры действуют на выдачу списка. Наблюдение охватывает всю карту.

Для быстрого кадра из текущей камеры вызовите `scene_render` с `{"liveScene":true,"models":false,"textures":false}`. Окно можно оставить свёрнутым. Поле зрения и пропорции кадра задаются в запросе. Для другого ракурса укажите `eye` и `target`. Передайте его `renderId` в `scene_pick` с `x,y` или массивом `pixels` до 128 пар. Изменившийся кадр нужно построить заново. Для проверки перекрытий вызовите `hammer_pick` с `{"liveScene":true,"layers":8}`. Для ID выделенного объекта используйте `selection_inspect` с `liveScene=true`.

**Проверка.** `scene_render` с `liveTerrain=true` показывает несохранённые сетки поверх сохранённой сцены. `scene_pick` определяет объект и ближайшую вершину на видимой стороне. `terrain_watch` ждёт ручной правки до 30 секунд. `terrain_batch` объединяет мазки в один шаг отмены черновика. Для сверки внешних изменений вызовите `terrain_sync`. Перед применением используйте `terrain_preview` и `terrain_validate`.

**Ограничения.** Рендер показывает геометрию с упрощённым освещением. `clip_generate` строит выпуклые призмы. `player_route` оценивает путь по статичной геометрии, не воспроизводит физику конкретной игры. Для заметок и истории между сеансами включайте `persist=true` явно. Окончательно проверяйте карту после компиляции в игре.
