# Remote Manager — заметки для ИИ-агентов

Менеджер SSH-, RDP- и VNC-подключений.

- **2.x — текущая версия, её и выпускаем** (`app/`, .NET 10):
  - `app/RemoteManager.App` — приложение для Windows, Linux и macOS на Avalonia;
  - `app/RemoteManager.Android` — приложение для Android;
  - `app/RemoteManager.Core` — общая логика. Часть файлов подключена из `src/`, поэтому правка в `src/` может затронуть и 2.x, и 1.x (там .NET Framework 4.8, синтаксис C# осторожный).
- **1.x — прежние приложения**: Windows (WinForms, `src/`), Linux (GTK 3 + VTE, `linux/`), macOS (SwiftUI, `macos/`).

Видимое название — Remote Manager. Имена хранилища паролей, папок настроек, файлов релиза и `ProductName` остаются «SSH Manager»: на них опираются установленные версии.

## Навигация по коду
- Граф кода: `graphify-out/graph.json`. Если папки нет или код сильно поменялся — `graphify update .` (без модели и сети).
- Перед поиском по коду: `graphify query "<вопрос>"`, затем читать только найденные места. `graphify explain "<класс>"`, `graphify path "<A>" "<B>"`.
- Единая спецификация интерфейса всех платформ: `docs/ui-spec.md`.
- План добавления VNC: `docs/vnc-plan.md`.

## Сборка и проверки 2.x
- Тесты: `dotnet test app/RemoteManager.Core.Tests -c Release` и `dotnet test app/RemoteManager.App.Tests -c Release`.
- Терминал: `RemoteManager.exe --pty-selftest` (файл из `app/RemoteManager.App/bin/Release/net10.0/`).
- Снимки окон при разных масштабах и тест сохранения диалогов: `pwsh tests/app/render.ps1`; живой SSH: `tests/app/live-ssh.ps1`.
- Android: `dotnet build app/RemoteManager.Android -c Debug -p:RuntimeIdentifier=android-arm64`. Нужны Android SDK 36 и JDK 21; если они не находятся, пути задаются через `-p:AndroidSdkDirectory=…` и `-p:JavaSdkDirectory=…`.
- Тесты не должны трогать настоящие `~/.ssh` и хранилище паролей: временная папка и `SshPasswords.Store` в памяти.

## Сборка и проверки 1.x
- Windows: `./build.ps1 -AppOnly -OutputDirectory build/check`, проверки — `tests/windows/README.md`.
- Linux: тесты `python3 -m unittest discover -s linux/tests` в образе `tests/linux-ui/Dockerfile`; встроенный RDP — `sh tests/linux-ui/run-rdp-check.sh`.
- macOS: собирается только в GitHub Actions (`build-release.yml`, задание `macos`).
- Тестовые серверы: `tests/xrdp/` (RDP и SSH, учётная запись `tester`).

## Правила
- Коммиты без строки `Co-Authored-By` и без упоминания ассистента.
- Новые подписи интерфейса сначала в `docs/ui-spec.md`, потом в код: в `app/RemoteManager.App` и, если функция есть на телефоне, в `app/RemoteManager.Android`.
- Выпадающие списки — только с полем поиска: `SelectBox` на компьютере, `ShowPicker` на Android.
- Файлы с кириллицей и обратными слешами править через редактор или Python-скрипт, не через bash heredoc.
- Релиз — только по прямому решению владельца; выпускает `.github/workflows/app-release.yml`:
  1. заметки `docs/releases/<версия>.md`, коммит в `main`;
  2. тег `v2.X.Y` — сборка всех платформ, проверки и публикация; версия берётся из тега;
  3. пробный запуск без публикации: `gh workflow run app-release.yml --ref main -f tag=v2.X.Y`.
- Релизы 1.x (`release.yml`, теги `v1.*`) описаны в `docs/vnc-plan.md`, Фаза 8.
