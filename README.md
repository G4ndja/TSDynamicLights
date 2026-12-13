# TSDynamicLights

> **Vibecoded**

| Before / До | After / После |
| :---: | :---: |
| ![Tavern before](https://raw.githubusercontent.com/G4ndja/TSDynamicLights/main/docs/before_tavern.jpg) | ![Tavern after](https://raw.githubusercontent.com/G4ndja/TSDynamicLights/main/docs/after_tavern.jpg) |
| ![Lantern and workbench before](https://raw.githubusercontent.com/G4ndja/TSDynamicLights/main/docs/before_lantern.jpg) | ![Lantern and workbench after](https://raw.githubusercontent.com/G4ndja/TSDynamicLights/main/docs/after_lantern.jpg) |

**I recommend using this mod with my other mods!**

**Рекомендую использовать с другими моими модами!**

- [TSDynamicWeatherEffects](https://thunderstore.io/c/talespire/p/TSModding/TSDynamicWeatherEffects/)
- [TSCustomLut](https://thunderstore.io/c/talespire/p/TSModding/TSCustomLut/)
- [TSTerrainGenerator](https://thunderstore.io/c/talespire/p/TSModding/TSTerrainGenerator/)
- [TSDynamicFoV](https://thunderstore.io/c/talespire/p/TSModding/TSDynamicFoV/)

## English

Light a tavern with flickering torches or aim a spotlight at a hidden door. **TSDynamicLights** lets the GM place lights directly on a TaleSpire board. Players with the mod see the GM’s lighting and choose their own graphics settings.

### Features

- **Point lights and spotlights.** Set height, radius, brightness and color. Pick a swatch, adjust RGB or enter a hex value. Turn on **Torch Flicker** for a point light to vary its position, brightness and warmth.
- **Shadows.** Walls, props and moving miniatures cast shadows. Choose sharp or soft shadows for each light, or turn its shadows off.
- **Local graphics.** Choose **PCSS Map** for adjustable softness, a map resolution from 256 to 2048 and a 30 or 60 Hz refresh setting. **Native** uses the game’s lights and shadow settings. If the custom renderer cannot start, the mod switches to Native.
- **Board saves and multiplayer.** The GM’s lights are saved per board under `BepInEx/config/TSDynamicLights/boards/`. Players joining the board receive the current lighting automatically. Only the active GM can edit it.

### Controls

- **Delete** opens and closes the panel. Change **MenuKey** in your mod manager’s config editor. **EN / RU** switches the menu language.
- As GM, choose **+ Point Light** or **+ Spotlight**, then left-click a surface. For a spotlight, click again to aim it.
- Select a light on the board or in the list. Drag the arrows in **Move Axes** or the rings in **Rotate Rings**. Right-click a slider to restore its default.
- **Right-click** on the board or press **Esc** to cancel placement or dragging. **Esc** also leaves a text field or closes the menu.

### Installation

Install **BepInExPack** in your TaleSpire profile in **Gale** or **r2modman**. Import the `TSDynamicLights-<version>.zip` package from [GitHub Releases](https://github.com/G4ndja/TSDynamicLights/releases) as a local mod. Install it on each computer that should display the lights.

---

## Русский

Осветите таверну мерцающими факелами или направьте луч прожектора на потайную дверь. **TSDynamicLights** позволяет мастеру расставлять светильники прямо на доске TaleSpire. Игроки с модом видят освещение мастера и настраивают графику у себя.

### Возможности

- **Точечный свет и прожекторы.** Настройте высоту, радиус, яркость и цвет. Выберите оттенок из палитры, задайте RGB или введите HEX-код. Включите **Факел** у точечного светильника, чтобы свет колыхался и менял яркость и оттенок.
- **Тени.** Стены, предметы и движущиеся миниатюры отбрасывают тени. Для каждого источника можно выбрать резкие или мягкие тени либо отключить их.
- **Локальная графика.** В режиме **Карта / PCSS** можно настроить мягкость теней, разрешение карты от 256 до 2048 и частоту обновления 30 или 60 Гц. Режим **Нативный** использует освещение и настройки теней игры. Если собственный рендерер мода не запускается, мод переходит в нативный режим.
- **Сохранения и сетевая игра.** Светильники мастера сохраняются отдельно для каждой доски в `BepInEx/config/TSDynamicLights/boards/`. При входе на доску игроки автоматически получают текущее освещение. Редактирует его только активный мастер.

### Управление

- **Delete** открывает и закрывает окно. Переназначить клавишу можно в параметре **MenuKey** в редакторе конфигурации менеджера модов. **EN / RU** переключает язык меню.
- В режиме мастера выберите **+ Точечный** или **+ Прожектор** и щёлкните ЛКМ по поверхности. Второй щелчок задаёт направление прожектора.
- Выберите светильник на доске или в списке. Тяните стрелки в режиме **Оси перемещения** или кольца в режиме **Кольца вращения**. ПКМ по ползунку возвращает исходное значение.
- **ПКМ** на доске или **Esc** отменяет размещение и перетаскивание. **Esc** также завершает ввод текста или закрывает окно.

### Установка

Установите **BepInExPack** в профиль TaleSpire в **Gale** или **r2modman**. Импортируйте пакет `TSDynamicLights-<версия>.zip` из [GitHub Releases](https://github.com/G4ndja/TSDynamicLights/releases) как локальный мод. Установите его на каждом компьютере, где должно отображаться освещение.

---

### Credits, Open-Source Algorithms & License

- The modding flag and login badge are adapted from [SetInjectionFlag](https://github.com/TaleSpire-Modding/SetInjectionFlag) by Barry Coding and HolloFox (MIT).
- Soft shadow filtering is based on Percentage-Closer Soft Shadows (PCSS) by Randima Fernando, NVIDIA.

[Third-party notices](https://github.com/G4ndja/TSDynamicLights/blob/main/THIRD-PARTY-NOTICES.md) · [MIT License](https://github.com/G4ndja/TSDynamicLights/blob/main/LICENSE)
