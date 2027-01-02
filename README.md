<p align="center">
  <img src="haku.png" alt="Hako" width="160">
</p>

<h1 align="center">Hako</h1>

<p align="center">
  Нативный лаунчер Minecraft для macOS и Windows с входом через Microsoft и каталогом Modrinth.
</p>

<p align="center">
  <a href="https://github.com/Liis17/Hako/releases">Скачать</a> ·
  <a href="https://hako.liis17.com">Сайт</a>
</p>

## Возможности

- **Вход через Microsoft**, offline-режим и запуск без аккаунта.
- **Сборки Vanilla и Fabric** с фоновой установкой, независимой Java и Fabric API.
- **Каталог Modrinth**: моды и ресурспаки в сборку, датапаки в выбранный мир — с зависимостями и обновлениями.
- **Миры и скриншоты**: просмотр, датапаки, удаление, Quick Look и перетаскивание в Finder/Проводник.
- **Резервные копии** сборок (`.hakobackup`, в том числе без миров) и миров (`.hakoworld`) с восстановлением.
- **Учёт времени игры** по аккаунтам и сборкам, даже при закрытом лаунчере.
- **Хранилище**: свободное и занятое место, размер сборок по категориям.
- **Автообновление** из стабильных релизов GitHub.
- Интерфейс на русском и английском, язык меняется без перезапуска.

CurseForge пока не поддерживается.

## Платформы

| Платформа | Технологии | Требования | Проект |
|-----------|------------|------------|--------|
| macOS | SwiftUI, SwiftData | macOS 27.0+, Xcode 27 | `macos/Hako/Hako.xcodeproj` |
| Windows | WinUI 3, .NET 10 | Windows 10 1809+ | `windows/Hako/Hako.csproj` |

Платформы развиваются и выпускаются независимо: релизы помечаются тегами `macos-vX.Y.Z` и `windows-vX.Y.Z`.

## Сборка

macOS (Debug, без подписи):

```sh
xcodebuild -project macos/Hako/Hako.xcodeproj -scheme Hako -configuration Debug build CODE_SIGNING_ALLOWED=NO
```

Windows:

```sh
dotnet build windows/Hako/Hako.csproj
dotnet test windows/Hako.Tests
```

## Структура репозитория

| Путь | Содержимое |
|------|------------|
| `macos/` | macOS-клиент и помощник учёта времени игры |
| `windows/` | Windows-клиент, логика `Hako.Core` и тесты |
| `server/` | Серверы Auth и Pack (Rust), `compose.yaml` в корне |
| `site/` | Статический лендинг |
| `Obsidian/HakoVault/` | База знаний об архитектуре проекта |
| `.github/` | CI, тесты и публикация релизов |

## Лицензия

[MIT](LICENSE)
