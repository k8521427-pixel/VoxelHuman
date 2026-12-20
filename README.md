# VoxelHuman

Игра в стиле **Teardown**, но с разрушением воксельных людей: человечки и
объекты собраны из маленьких кубиков (вокселей) и разлетаются на них от
ударов и взрывов.

## Статус

Ранний прототип (v0.2): сцена строится кодом, девять воксельных человечков
из мелких кубиков 0,08 м,
ящики и кирпичная стена, физика разлёта вокселей.

## Управление

- **ЛКМ** — удар (локальное разрушение)
- **G** — взрыв
- **R** — заново поставить людей
- **ПКМ + мышь** — обзор
- **WASD / Q / E** — движение камеры, **Shift** — быстро

## Технологии

- Unity **6000.6.0f1**, Built-in Render Pipeline
- Вся геометрия и геймплей — кодом (`Assets/Scripts/VoxelHumanGame.cs`),
  сцена-пустышка создаётся через `VoxelHuman → Setup Scene`

## Сборка

Открыть проект в Unity 6000.6.0f1, меню **VoxelHuman → Setup Scene**,
затем Play. Билды из командной строки:

```bash
Unity -batchmode -quit -projectPath . -executeMethod BuildScript.SetupAndBuildWindows
Unity -batchmode -quit -projectPath . -executeMethod BuildScript.SetupAndBuildLinux
```

Скриншот прототипа (взрыв в кадре):

```bash
./Builds/Linux/VoxelHuman -shot 1.2 shot.png
```

## Планы

- Инструменты как в Teardown: кувалда, бомбы, огнемёт
- Воксельные дома и уровни, цели миссий
- Люди убегают от взрывов
- Android билд
