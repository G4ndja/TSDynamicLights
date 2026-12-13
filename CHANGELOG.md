# Changelog

## v0.2.7

### English

- Unsaved lighting stays in memory if a write fails. The mod retries before switching boards and protects unreadable files from being overwritten.
- Fixed lighting handover between GMs, including large boards and players connecting from multiple clients.
- Fixed missing prop and miniature shadows. Custom shadows use less temporary video memory and recover after a graphics reset.
- Native lighting takes over when custom rendering is unavailable. Right-clicking a spotlight slider now restores the correct default, and Esc cancels one action at a time.

### Русский

- При ошибке записи освещение остаётся в памяти. Мод повторяет сохранение до перехода на другую доску и защищает нечитаемые файлы от перезаписи.
- Исправлена передача управления светом между мастерами, в том числе на больших досках и при входе с нескольких клиентов.
- Исправлены пропадающие тени предметов и миниатюр. Карты теней требуют меньше временной видеопамяти и восстанавливаются после сброса графики.
- Если рендерер мода недоступен, включается нативное освещение. ПКМ по ползунку прожектора возвращает правильное значение, а Esc отменяет одно действие за раз.

## v0.2.6

### English
#### Highlights
- **Redesigned Menu Matching TSCustomLut Style**: Unified dark-slate card layout with crisp 1px borders, framed segmented buttons, sleek circular sliders with active fill, version header, and zero clipped text.
- **No More Click-Through or Accidental Camera Zoom**: Scrolling the lights list or clicking anywhere inside the menu now cleanly blocks TaleSpire camera zoom and clicks behind the window.

#### Fixes & Improvements
- **Tactile Toggle Buttons**: Replaced legacy checkboxes for light power (`ON / OFF`), **Torch Flicker**, and **Casts Shadows** with clear framed toggle buttons.
- **Right-Click Slider Reset & Color Presets**: Right-click any slider (or its label/value) to reset to default, and pick from 6 quick tabletop lighting color presets with one click.
- **Saved Window Position & Collapsible Graphics Card**: Remembers window position between sessions and lets GMs collapse the Local Graphics card for extra workspace.

---

### Русский
#### Главное
- **Обновлённый интерфейс в стиле TSCustomLut**: единый тёмный стиль карточек с чёткими рамками 1px, обрамлёнными кнопками, аккуратными круглыми ползунками с заливкой прогресса, версией в шапке и без обрезания шрифта.
- **Полная блокировка кликов и скролла камеры**: прокрутка списков и клики по меню больше не отдаляют камеру и не прокликивают интерфейс или доску насквозь.

#### Исправления и улучшения
- **Кнопки-переключатели вместо галочек**: питание светильника (`ВКЛ / ВЫКЛ`), **Факел** и **Тени** переведены на удобные тактильные кнопки с подсветкой активного состояния.
- **Сброс ползунков по ПКМ и пресеты цветов**: правый клик по любому ползунку сбрасывает значение по умолчанию, плюс добавлены 6 быстрых пресетов цвета света в один клик.
- **Сохранение позиции окна и сворачиваемый блок графики**: положение окна запоминается между запусками, а секцию локальной графики можно свернуть для удобства работы со светильниками.

---

## v0.2.5

### English
#### Highlights
- **Complete Prop & Clutter Shadows in PCSS Mode**: Crates, chests, tabletops, furniture, and small table clutter now cast full, crisp dynamic shadows from every direction — matching Native lighting while keeping soft PCSS penumbras.
- **Instant Shadow Updates in Build Mode**: Placing, moving, or deleting tiles and props — or toggling Hide Volumes — now updates nearby static light shadows automatically.

#### Fixes & Improvements
- **Fixed Missing Directional Shadows**: Resolved a regression that dropped shadow casters selectively on certain faces and prop types in Custom / PCSS mode.
- **No Light Bleed Through Close Props & Tables**: Improved shadow capture around lanterns, candles, and wall sconces so wide tabletops, nearby chests, open crates, and thin props block light accurately right up to the contact edge.
- **Hide Volume & Non-Shadow Prop Parity**: Hidden rooms and non-shadow-casting sub-objects (such as lantern glass or flame glows) are now skipped cleanly just like Native TaleSpire lighting.
- **Before / After Showcase**: Added Before / After screenshots to `README.md`.

---

### Русский
#### Главное
- **Полные тени от пропов и мелочовки в режиме PCSS**: ящики, сундуки, столы, мебель и мелкие предметы на столах теперь стабильно отбрасывают чёткие мягкие тени со всех сторон — как в нативном освещении, но с плавной полутенью PCSS.
- **Мгновенное обновление теней в режиме строительства**: установка, перемещение и удаление тайлов и пропов, а также переключение зон скрытия теперь сразу обновляют тени ближайших светильников.

#### Исправления и улучшения
- **Исправлены пропадающие тени от объектов**: устранена ошибка, из-за которой часть пропов и направлений вокруг источника выборочно не попадала в карту теней в режиме PCSS.
- **Убраны засветы сквозь столы и близкие объекты**: улучшен захват геометрии рядом с фонарями, свечами и факелами — широкие столешницы, сундуки, открытые ящики и мелкие предметы на столах корректно перекрывают свет прямо от линии контакта.
- **Совпадение с нативными правилами скрытия**: скрытые зоны и не отбрасывающие тени детали (стёкла фонарей, свечение огня) теперь игнорируются точно так же, как в штатном освещении TaleSpire.
- **Скриншоты «До / После»**: в `README.md` добавлены сравнения освещения до и после установки мода.

---

## v0.2.4

### English
#### Highlights
- **Bilingual EN / RU Interface**: Added an instant **EN / RU** language switcher in the top header of the lighting window (English by default, saved in config).
- **Updated Mod Icon & Documentation**: Refreshed the mod icon in the unified dark-slate lantern suite style and aligned repository documentation.

#### Fixes & Improvements
- **Faster Rendering & Lower Overhead**: Optimized both Custom PCSS and Native rendering paths, eliminated idle UI overhead when the menu is closed, reduced shadow VRAM footprint, and sped up per-frame light and miniature culling.
- **Cleaner Shadows Around Moving Cameras & Miniatures**: Fixed occasional glitches when panning quickly around torches, eliminated miniature shadow aliasing at high map resolutions, prevented torch sway from clipping distant shadow casters, and smoothed shadow penumbra angles straight beneath lights.
- **Reliable Multiplayer & Co-GM Sync**: Fixed co-GM authority conflicts when joining a board, ensured players follow a newly joined lower-ID GM immediately, and kept network sync active even if local disk saving temporarily fails.
- **Smoother Controls & Stability**: Fixed spotlight pitch dragging near vertical angles, prevented input/Escape conflicts with TaleSpire menus and chat fields, ensured TaleSpire's modding flag is always enabled, and protected unsaved board lights on shutdown or board switches.

---

### Русский
#### Главное
- **Двуязычный интерфейс `EN / RU`**: добавлен переключатель языка **EN / RU** в шапке окна освещения (по умолчанию английский, выбор сохраняется в конфиге).
- **Новая иконка и оформление**: обновлена векторная иконка мода в едином стиле линейки и приведены в порядок описания репозитория.

#### Исправления и улучшения
- **Выше производительность и ниже расход памяти**: ускорен шейдер мягких теней и нативный рендер, убраны лишние затраты интерфейса при закрытом окне, снижен расход видеопамяти под карты теней и ускорена проверка видимых миниатюр.
- **Чистые тени при движении камеры и миниатюр**: исправлены артефакты при быстром повороте камеры вокруг факелов, убрана резкость/лесенки теней миниатюр на высоком разрешении карт, устранено отсечение дальних препятствий при покачивании факела и сглажена полутень прямо под источником.
- **Надёжная сетевая синхронизация и работа с со-мастерами**: устранён конфликт прав при входе второго ГМ на доску, игроки сразу переключаются на основного ГМ, а временная ошибка записи файла больше не блокирует смену доски и синхронизацию.
- **Удобство управления и стабильность**: исправлено заедание ползунка наклона прожектора около вертикали, устранены конфликты `Esc` и мыши с игровыми меню и чатом, добавлена обязательная установка флага моддинга TaleSpire и гарантированное сохранение светильников при выходе.

---

## v0.2.3

### English
- Improved high-resolution (`1024` / `2048`) shadow performance with hardware Gather PCSS filtering, frustum face culling, and automatic screen-size resolution scaling.
- Calibrated Native Unity lighting brightness and falloff to match Custom PCSS output.
- Added selectable `30 Hz` / `60 Hz` shadow refresh rate for flickering torches and moving miniatures.

### Русский
- Ускорены карты теней высокого разрешения (`1024` / `2048`) за счёт аппаратной фильтрации, отсечения невидимых граней и адаптивного масштаба.
- Откалиброваны яркость и спад нативного освещения Unity для совпадения с режимом PCSS.
- Добавлен выбор частоты обновления теней `30 Гц` / `60 Гц` для факелов и движущихся миниатюр.
