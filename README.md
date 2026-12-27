# VideoVR — Quest 3 / 3S

VR-плеєр відео з папки **Download** на Meta Quest.

## Як працює

1. Скопіюйте `.mp4` (або `.mov`, `.mkv`, `.webm`) у **Download** на Quest:
   - через браузер у шоломі,
   - через **SideQuest** / **MQDH** / `adb push`,
   - або на ПК у `%USERPROFILE%\Downloads` для тесту в Editor.
2. Запустіть застосунок — з’явиться екран + панель керування.
3. Кнопки: **◀** попереднє · **▶/⏸** · **▶▶** наступне · **↻** оновити список.
4. **2D і 360°** — один плеєр для обох типів:
   - **Авто**: якщо в назві є `360`, `vr360`, `equirect` → 360°; інакше 2D на екрані.
   - **MODE** — цикл AUTO → 2D → 360 (примусовий режим).
   - **2D⇄360** — швидко перемкнути поточне відео.
5. Приклади назв: `movie.mp4` = 2D · `safari_360.mp4` = 360° · `clip_vr360.mp4` = 360°.
6. Під час роботи застосунку **режим сну вимкнено** — екран Quest не гасне.

## Сцена для збірки

**Відкривайте саме `Assets/Scenes/BasicScene.unity`** — це єдина робоча сцена.

У Hierarchy має бути лише:
- XR Origin (XR Rig)
- XR Interaction Manager
- EventSystem
- Directional Light
- Quest Video App

APK збирається з **BasicScene**, не з демо tutorial.

## Збірка APK (Quest 3S)

У Unity у верхньому меню:

1. **VideoVR → Apply Quest 3S Settings** (один раз, якщо щось збилось).
2. **VideoVR → Build APK for Quest 3S**.

Готовий файл: `Builds/VideoVR.apk`.

Або **File → Build Settings → Android → Build** — сцена вже `BasicScene`, платформа Android, ARM64 / Vulkan / OpenXR Quest 3S.

Потрібен Unity **2022.3.62f3** з модулем **Android Build Support** (SDK + NDK + OpenJDK) у Unity Hub.

## ADB: закинути відео на Quest

```powershell
adb devices
adb push "C:\path\to\video.mp4" /sdcard/Download/
```

## Структура коду

| Файл | Призначення |
|------|-------------|
| `QuestVideoCinemaApp.cs` | Плеєр, екран 2D/360°, VR UI, права Android, keep-awake, сканування Download |

## Editor

У Play Mode використовується `%USERPROFILE%\Downloads` — покладіть туди тестове `.mp4`.
