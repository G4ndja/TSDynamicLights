# TSDynamicLights

> ⚠️ **Vibecoded Mod** — Built with AI in Google Antigravity (MIT).  
> ⚠️ **Vibecoded мод** — создан с ИИ в Google Antigravity (MIT).

| Before (Vanilla TaleSpire) | After (TSDynamicLights) |
| :---: | :---: |
| ![Before — Tavern Interior](https://raw.githubusercontent.com/G4ndja/TSDynamicLights/main/docs/before_tavern.jpg) | ![After — Tavern Interior](https://raw.githubusercontent.com/G4ndja/TSDynamicLights/main/docs/after_tavern.jpg) |
| ![Before — Lantern & Workbench](https://raw.githubusercontent.com/G4ndja/TSDynamicLights/main/docs/before_lantern.jpg) | ![After — Lantern & Workbench](https://raw.githubusercontent.com/G4ndja/TSDynamicLights/main/docs/after_lantern.jpg) |

---

## English

GM-controlled multiplayer dynamic lighting editor for **TaleSpire** (BepInEx 5 + Photon).  
**Place custom point lights, flickering torches, and directional spotlights with soft dynamic shadows from walls, props, and miniatures** — with **smooth, low-overhead performance** and an optional Native mode for lighter GPUs. Works great right out of the box.

### Features
- **Point Lights & Spotlights with 3D Gizmos**: Click any surface to place lights, then fine-tune position, height, radius, brightness, color (RGB / HEX), and spotlight aim using interactive **Move Axes** and **Rotate Rings** right on the board.
- **Soft PCSS or Calibrated Native Shadows**: Switch live between **PCSS Map** (`256`–`2048`, contact-hardening soft shadows that react to tiles, props, and moving miniatures) and **Native** (TaleSpire's built-in Unity lighting calibrated to match brightness, great for macOS / lighter GPUs).
- **Living Torch Flicker**: Toggle **Torch flicker** on any point light for warm, organic firelight sway and irregular flame flicker with selectable **30 Hz / 60 Hz** shadow updates.
- **Automatic Multiplayer Sync & Per-Board Saving**: Only the Game Master edits board lighting; lights are saved per board in `BepInEx/config/TSDynamicLights/boards/` and automatically synced to every connected player over Photon.
- **Clean EN / RU Menu**: Compact dark UI with live shadow-caster counter, personal local graphics settings for every player, and an instant **EN / RU** language switcher in the header.

### Controls
- **`Delete`** — Open / close the `TSDynamicLights` menu (`Esc` cancels active placement/dragging or closes the menu). Rebindable via your mod manager's **Config editor**.
- **LMB** — Place, move, aim, or select lights on the board; drag the **X / Y / Z** arrows or rotation rings to adjust the selected light (`RMB` / `Esc` cancels).
- **RMB on slider** — Reset any slider to its default value.

### Installation
- Install via **Gale** or **r2modman** directly from Thunderstore, or import the `.zip` from [GitHub Releases](https://github.com/G4ndja/TSDynamicLights/releases) as a local mod.

---

## Русский

Мультиплеерный редактор динамического освещения для **TaleSpire** под управлением мастера (BepInEx 5 + Photon).  
**Размещайте на доске точечные светильники, живые факелы и прожекторы с мягкими тенями от стен, объектов и миниатюр** — с **высокой производительностью** и альтернативным нативным режимом для слабых видеокарт. Всё готово к работе сразу после установки.

### Возможности
- **Точечные светильники и прожекторы с 3D-гизмо**: ставьте свет кликом по любой поверхности и настраивайте высоту, радиус, яркость, цвет (RGB / HEX) и направление луча прямо на доске через **Оси перемещения** и **Кольца вращения**.
- **Мягкие тени PCSS или откалиброванный Нативный режим**: мгновенное переключение между **Картой / PCSS** (`256`–`2048`, мягкие тени с учётом тайлов, пропов и движущихся миниатюр) и **Нативным** режимом (штатный свет TaleSpire / Unity с выровненной яркостью — отлично подходит для macOS и слабых GPU).
- **Режим «Факел»**: реалистичное живое пламя с лёгким покачиванием и мерцанием света и теней, плюс выбор частоты обновления теней **30 Гц / 60 Гц**.
- **Сетевая синхронизация и сохранение по доскам**: свет редактирует только ГМ, настройки хранятся отдельно для каждой доски в `BepInEx/config/TSDynamicLights/boards/` и автоматически передаются всем игрокам на доске через Photon.
- **Удобный интерфейс `EN / RU`**: компактное тёмное окно со счётчиком активных источников, личными настройками графики у каждого игрока и переключателем языка **EN / RU** в шапке.

### Управление
- **`Delete`** — открыть / закрыть меню `TSDynamicLights` (`Esc` отменяет текущее действие или закрывает меню). Клавишу можно переназначить в **Config editor** менеджера модов.
- **ЛКМ** — установка, перемещение, наведение и выбор светильников на доске; перетаскивание стрелок или колец **X / Y / Z** редактирует выбранный источник (`ПКМ` / `Esc` — отмена).
- **ПКМ по ползунку** — сброс параметра к значению по умолчанию.

### Установка
- Установите через **Gale** или **r2modman** из Thunderstore либо импортируйте `.zip` из [GitHub Releases](https://github.com/G4ndja/TSDynamicLights/releases) как локальный мод.

---

### Credits, Open-Source Algorithms & License
- **Modding Flag & Login Badge**: Adapted from [SetInjectionFlag](https://github.com/TaleSpire-Modding/SetInjectionFlag) (`Barry Coding`, `HolloFox`, MIT).
- **Soft Shadow Filtering (PCSS)**: Based on Percentage-Closer Soft Shadows (Randima Fernando, NVIDIA).

Full legal notices: [THIRD-PARTY-NOTICES.md](https://github.com/G4ndja/TSDynamicLights/blob/main/THIRD-PARTY-NOTICES.md) · Licensed under the **[MIT License](https://github.com/G4ndja/TSDynamicLights/blob/main/LICENSE)**.
