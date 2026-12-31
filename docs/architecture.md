# Архитектура и разработка

[Запуск](../README.md) · [Синхронизация](sync.md) · [Результаты анализа](analysis.md)

Avalonia отображает представления, ReactiveUI связывает их с моделями представлений, а прикладные сервисы управляют файлами, SQLite и сетью. Парсеры FB2, FB2.ZIP, EPUB и [TXT](../MoonBooks.Core/Parsing/TextBookParser.cs) приводят книги к общей модели текста для разметки и расчёта позиции. [Окно озвучки](../MoonBooks/Views/NarrationWindow.axaml.cs) может запустить отдельный процесс Codex CLI или локальный [обработчик Python](../MoonBooks/Narration/worker.py). Вариант с системным голосом Windows работает внутри приложения.

## Карта решения

Все шесть проектов [MoonBooks.sln](../MoonBooks.sln) ориентированы на `net10.0`.

| Проект | Ответственность и зависимости |
| --- | --- |
| [MoonBooks.Core](../MoonBooks.Core/MoonBooks.Core.csproj) | Сущности библиотеки, текстовые блоки, позиция, интерфейсы парсеров и облачных провайдеров, кодек Moon+. У проекта нет ссылок на UI, EF Core и сторонние пакеты. |
| [MoonBooks.Fb2Parser](../MoonBooks.Fb2Parser/Fb2BookParser.cs) | `Fb2.Document`, разделы FB2, метаданные, двоичные ресурсы и сноски. Коды жанров переводятся через [встроенный словарь](../MoonBooks.Fb2Parser/Genres/fb2-genres.json). |
| [MoonBooks.EpubParser](../MoonBooks.EpubParser/EpubBookParser.cs) | `VersOne.Epub` задаёт порядок чтения и навигацию. `AngleSharp` разбирает HTML глав и ссылки на сноски. Оба парсера зависят от Core. |
| [MoonBooks](../MoonBooks/MoonBooks.csproj) | Исполняемый проект с Avalonia, ReactiveUI, EF Core SQLite, сервисами импорта и синхронизации, разметкой и отрисовкой страниц. Ссылается на Core и оба парсера. |
| [MoonBooks.Tests](../MoonBooks.Tests/MoonBooks.Tests.csproj) | xUnit, временные файлы и SQLite. Проверяет основные проекты без запуска полноценного окна. |
| [MoonBooks.UiTests](../MoonBooks.UiTests/MoonBooks.UiTests.csproj) | Сквозная проверка в Avalonia.Headless с отдельным профилем, настоящими представлениями, вводом мыши и клавиатуры. |

```mermaid
flowchart TD
    UI["Представления Avalonia"] --> VM["ShellViewModel"]
    VM --> Books["LibraryViewModel"]
    VM --> Reader["ReaderViewModel"]
    VM --> Sync["SyncService и SyncEngine"]
    Books --> Import["BookImportService"]
    Books --> Library["LibraryService"]
    Watch["LibraryWatcher"] --> Import
    Sync --> Import
    Sync --> Remote["ISyncProvider"]
    Sync --> DB[("SQLite")]
    Sync --> Parser["IBookParser"]
    Library --> DB
    Import --> DB
    Import --> Parser
    Import --> Files["Файлы книг и обложки"]
    Reader --> Library
    Reader --> Parser
    Reader --> Layout["PageLayoutEngine"]
    Layout --> Page["PageSlice"]
    Page --> View["PagePresenter"]
```

## Запуск и навигация

1. [Program](../MoonBooks/Program.cs) настраивает платформу Avalonia, шрифт Inter и ReactiveUI. [App.axaml](../MoonBooks/App.axaml) подключает ресурсы и [ViewLocator](../MoonBooks/ViewLocator.cs), который по соглашению имён сопоставляет `LibraryViewModel` с `LibraryView` и другие страницы с их представлениями.
2. [App.OnFrameworkInitializationCompleted](../MoonBooks/App.axaml.cs) создаёт хост и регистрирует сервисы. Путь базы задаёт [AppPaths](../MoonBooks/Services/AppPaths.cs). Сервисы получают `IDbContextFactory<BookDbContext>` и создают контекст на время операции.
3. [ShellViewModel.InitializeAsync](../MoonBooks/ViewModels/ShellViewModel.cs) применяет миграции, создаёт папку книг и «Избранное», запускает наблюдатель, загружает библиотеку и запускает планировщик. Изменение пути или флажка наблюдения перезапускает наблюдатель.
4. Оболочка хранит одну модель библиотеки и одну модель настроек. При открытии книги она запрашивает синхронизацию и создаёт собственный `ReaderViewModel` через `ActivatorUtilities`. Возврат на полку и закрытие окна дожидаются сохранения изменённой позиции и освобождения сеанса. На полке также обновляется каталог и запускается обмен.

## От файла до карточки

[BookImportService](../MoonBooks/Services/BookImportService.cs) принимает список путей или файлы верхнего уровня каталога. Для каждого пути выбирается первый [IBookParser](../MoonBooks.Core/Parsing/IBookParser.cs), у которого `CanParse` вернул `true`.

1. Импорт вычисляет SHA-256 потоком и открывает [IBookSession](../MoonBooks.Core/Parsing/IBookSession.cs), чтобы прочитать метаданные, количество глав и длину текста. Одновременно обрабатывается до двух путей. Запись защищена `SemaphoreSlim`.
2. Совпадение `FileHash` при обычном импорте даёт `SkippedDuplicate`. Возврат исходного файла с прежним именем восстанавливает недостающую книгу без потери связей. Совпадение `FileName` при разных хешах даёт `Conflict`. При ручном импорте [LibraryViewModel](../MoonBooks/ViewModels/LibraryViewModel.cs) показывает диалог и передаёт решение в `ResolveConflictAsync`.
3. Если исходный и конечный пути различаются, сервис пишет уникальный `.partial`, сверяет хеш и переносит файл. При согласованной замене `File.Replace` сохраняет резервную копию до записи каталога. Если сохранение SQLite завершилось ошибкой, приложение пытается вернуть исходный файл. [CoverCache](../MoonBooks/Services/CoverCache.cs) создаёт JPEG с длинной стороной до 300 пикселей. [CategoryService](../MoonBooks/Services/CategoryService.cs) сопоставляет жанры с категориями. Затем EF Core сохраняет запись и связи.
4. При открытии [ReaderViewModel](../MoonBooks/ViewModels/ReaderViewModel.cs) открывает сеанс чтения по пути `LibraryPath + FileName`. В SQLite остаются сведения о книге, количество глав и длина текста. Полный текст и иллюстрации берутся из файла.

[LibraryWatcher](../MoonBooks/Services/LibraryWatcher.cs) объединяет события создания и переименования за 700 мс и передаёт пути тому же сервису импорта. Для внешнего удаления предусмотрена пометка `IsMissing`. Фоновая обработка не показывает диалог разрешения конфликта.

## Позиция и страницы

[BookContent](../MoonBooks.Core/Content/BookContent.cs) содержит главы, оглавление, ресурсы и карту сносок. Глава FB2 обычно соответствует верхнеуровневой секции основного тела книги, а глава EPUB — элементу `ReadingOrder`. Вложенные секции FB2 попадают в блоки родительской главы.

[BookPosition](../MoonBooks.Core/Reading/BookPosition.cs) хранит индекс главы с нуля и смещение в её [нормализованном тексте](../MoonBooks.Core/Content/PlainText.cs). Для трёх блоков «Лес», пустая строка и «Дом» получается строка `Лес\n\nДом`. «Дом» начинается со смещения 5. Между главами дополнительных разделителей нет.

```text
TotalChars = сумма PlainTextLength всех глав
Percent = 100 × (сумма длин предыдущих глав + CharOffset) / TotalChars
```

Для пустой книги модель чтения использует делитель не меньше 1. [PageLayoutEngine](../MoonBooks/Reading/PageLayoutEngine.cs) измеряет блоки текущей главы через `TextLayout` и формирует [PageSlice](../MoonBooks/Reading/PageModels.cs) с границами в исходном тексте. После изменения размера окна или шрифта `PageIndexFor` ищет страницу по смещению. [PagePresenter](../MoonBooks/Views/PagePresenter.cs) отображает фрагменты. При перелистывании опорной точкой служит начало левой страницы. При смене режима, размера шрифта и переходе к цитате модель сохраняет исходное смещение.

[BookPaginator](../MoonBooks/Reading/BookPaginator.cs) в фоне подсчитывает страницы остальных глав. Ключ кэша учитывает файл, ширину колонки, высоту страницы и параметры текста. До окончания подсчёта рядом с оценкой виден знак `~`. Изображения для страниц загружаются из текущего сеанса.

[ReaderTools](../MoonBooks/Reading/ReaderTools.cs) ищет совпадения по главам и проверяет цитаты по исходному тексту. [ReaderViewModel.Tools](../MoonBooks/ViewModels/ReaderViewModel.Tools.cs) управляет боковыми панелями, закладками, пометками и отменой запроса. Для выделения [PageFragment.OffsetAt](../MoonBooks/Reading/PageModels.cs) сопоставляет добавленные при вёрстке отступы и мягкие переносы с позициями в книге.

[ReaderView.Input](../MoonBooks/Views/ReaderView.Input.cs) обрабатывает клавиатуру и указатель. [ReaderView.Scroll](../MoonBooks/Views/ReaderView.Scroll.cs) восстанавливает видимую строку по смещению, обновляет позицию при движении текста и управляет таймером автопрокрутки.

Правила нормализации влияют и на сохранённые позиции, и на [обмен с Moon+](moonplus-format.md). При изменении блоков проверяйте текст, длину и смещение после обратного преобразования.

[ReaderViewModel.Speech](../MoonBooks/ViewModels/ReaderViewModel.Speech.cs) связывает позицию с событиями [SpeechPlayer](../MoonBooks/Reading/SpeechPlayer.cs). В Windows синтезатор System.Speech создаётся при открытии инструмента. При озвучивании главы события прогресса переводятся в смещения исходного текста. Для выделенной цитаты текущая позиция не меняется. На других платформах кнопка скрыта.

## Данные и настройки

Связи, ограничения и индексы описаны в [BookDbContext](../MoonBooks/Data/BookDbContext.cs). Физическое расположение файлов приведено в [руководстве](guide.md).

| Таблица | Важные свойства |
| --- | --- |
| `Books` | Уникальны `FileHash` и `FileName`. Для имени задано сравнение SQLite `NOCASE`. Путь к библиотеке хранится отдельно. |
| `Authors`, `BookAuthors` | Связь многие ко многим. Поле `Order` задаёт порядок авторов на карточке. |
| `Categories`, `BookCategories` | Уникальная пара `Kind + Name`. Связь помечается `Auto` или `Manual`. Системное «Избранное» имеет тип `Collection`. |
| `ReadingStates` | Не более одной записи на `BookId`. Процент в диапазоне 0–100, времена `UpdatedAtUtc` и `SyncedAtUtc` в миллисекундах Unix. Удаление книги каскадно удаляет её позицию и записи в таблицах связей. |
| `SyncQueue` | Повторные попытки, последняя ошибка и `NextAttemptUtc`. Сейчас движок ставит в очередь только `UploadPosition`. |
| `RemoteFileStates` | Путь с областью провайдера и каталога, ETag, хеш проверенного локального файла и даты сверки. |

[SettingsService](../MoonBooks/Services/SettingsService.cs) хранит [AppSettings](../MoonBooks/Services/AppSettings.cs) в JSON с именами полей в camelCase, последовательно выполняет записи через `settings.json.tmp` и публикует снимки в `Changes`. Локальные закладки и заметки ссылаются на `BookId`. Секреты провайдеров вынесены в [ISecretStore](../MoonBooks/Services/ISecretStore.cs).

## Проверки при разработке

После [сборки Release](../README.md) можно выполнить все тесты или выбрать группу.

```sh
dotnet test MoonBooks.sln -c Release --no-build
dotnet test MoonBooks.UiTests -c Release --no-build
dotnet test MoonBooks.Tests -c Release --no-build --filter "FullyQualifiedName~ParserAndImportTests"
dotnet test MoonBooks.Tests -c Release --no-build --filter "FullyQualifiedName~SyncEngineTests|FullyQualifiedName~MoonPlusCodecTests"
```

| Изменение | Какие тесты открыть |
| --- | --- |
| Модель, индексы, каскадное удаление | [BookDbContextTests](../MoonBooks.Tests/BookDbContextTests.cs) |
| Парсеры, кодировки, дубликаты, конфликты | [ParserAndImportTests](../MoonBooks.Tests/ParserAndImportTests.cs) |
| Разметка, переносы, смещения | [PlainTextTests](../MoonBooks.Tests/PlainTextTests.cs), [PageLayoutTests](../MoonBooks.Tests/PageLayoutTests.cs) |
| Поиск, заметки и работа читалки | [ReaderToolsTests](../MoonBooks.Tests/ReaderToolsTests.cs), [ReaderInteractionTests](../MoonBooks.UiTests/ReaderInteractionTests.cs) |
| Отмена удаления и возврат файла | [LibrarySafetyTests](../MoonBooks.Tests/LibrarySafetyTests.cs) |
| Настройки, хранение секретов и перенос | [SettingsAndFolderTests](../MoonBooks.Tests/SettingsAndFolderTests.cs) |
| Позиции, очередь и формат `.po` | [SyncEngineTests и MoonPlusCodecTests](../MoonBooks.Tests/SyncEngineTests.cs) |

Для проверки соответствия модели последней миграции нужен инструмент `dotnet-ef` версии 10.x. После изменения сущностей сначала пересоберите приложение.

```sh
dotnet ef migrations has-pending-model-changes --project MoonBooks --configuration Release --no-build
```

[BookDbContextFactory](../MoonBooks/Data/BookDbContextFactory.cs) для инструментов EF использует `moonbooks.design.db`. Приложение открывает `moonbooks.db` в профиле и применяет [миграции](../MoonBooks/Data/Migrations/) при старте. Ручное обновление проектной базы для первого запуска не требуется.

## Где расширять функциональность

- **Ещё один формат.** Реализуйте `IBookParser`, добавьте значение [BookFormat](../MoonBooks.Core/Domain/Enums.cs) и зарегистрируйте реализацию в `App.axaml.cs`. Проверьте явные списки расширений в [DialogService](../MoonBooks/Services/DialogService.cs), `LibraryWatcher` и [SyncEngine](../MoonBooks/Services/SyncEngine.cs), а также подпись формата в [BookCardViewModel](../MoonBooks/ViewModels/BookCardViewModel.cs).
- **Ещё один провайдер.** Реализуйте [ISyncProvider](../MoonBooks.Core/Sync/SyncContracts.cs), добавьте вариант `SyncProviderKind` и ветку в [SyncProviderFactory](../MoonBooks/Services/SyncProviderFactory.cs). Настройки подключения проходят через [SettingsView](../MoonBooks/Views/SettingsView.axaml) и [SettingsViewModel.Sync](../MoonBooks/ViewModels/SettingsViewModel.Sync.cs). Проверьте листинг, чтение и запись на отдельной папке, включая одинаковые имена и восстановление связи.
