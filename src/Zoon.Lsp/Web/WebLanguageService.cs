using System.Text.Json;
using System.Text.RegularExpressions;
using Zoon.Lsp.Completion;
using Zoon.Lsp.Cpp;
using Zoon.Lsp.Protocol;
using Zoon.Sdk.Models;

namespace Zoon.Lsp.Web;

/// <summary>
/// Языковой сервис уровня Visual Studio для всего Веба (TypeScript, TSX, JavaScript, JSX, HTML, CSS, SCSS, JSON):
/// - Точечное автодополнение членов объектов после '.' (console., document., window., Math., JSON., Object., Array/String/Promise);
/// - Автодополнение HTML5 / JSX тегов после '&lt;' и атрибутов внутри тега;
/// - Автодополнение CSS/SCSS свойств и контекстных значений после ':';
/// - Fuzzy / CamelCase поиск, Parameter Info (Signature Help), Hover, Go-to-Definition (F12) и Quick Fix.
/// </summary>
public sealed partial class WebLanguageService : ILanguageIntelligenceProvider
{
    private sealed record WebSymbolSpec(
        string Label,
        string InsertText,
        CompletionKind Kind,
        string ShortType,
        string Detail,
        string? Doc = null,
        int Priority = 60);

    private static readonly WebSymbolSpec[] TsJsGlobals =
    [
        new("useState", "useState", CompletionKind.Method, "[S, Dispatch]", "useState<T>(initialState: T): [T, Dispatch<SetStateAction<T>>]", "React Hook локального состояния компонента.", 85),
        new("useEffect", "useEffect", CompletionKind.Method, "void", "useEffect(effect: EffectCallback, deps?: DependencyList): void", "React Hook побочных эффектов и подписок.", 85),
        new("useMemo", "useMemo", CompletionKind.Method, "T", "useMemo<T>(factory: () => T, deps: DependencyList): T", "Мемоизация вычисляемого значения React.", 80),
        new("useCallback", "useCallback", CompletionKind.Method, "T", "useCallback<T>(callback: T, deps: DependencyList): T", "Мемоизация функции-коллбэка React.", 80),
        new("useRef", "useRef", CompletionKind.Method, "RefObject<T>", "useRef<T>(initialValue: T): MutableRefObject<T>", "Мутабельная ссылка на DOM-узел или значение.", 80),
        new("console", "console", CompletionKind.Variable, "Console", "var console: Console", "Глобальный объект отладочной консоли браузера / Node.js.", 82),
        new("document", "document", CompletionKind.Variable, "Document", "var document: Document", "DOM-документ текущей веб-страницы.", 80),
        new("window", "window", CompletionKind.Variable, "Window", "var window: Window & typeof globalThis", "Глобальное окно браузера.", 78),
        new("fetch", "fetch", CompletionKind.Method, "Promise<Response>", "fetch(input: RequestInfo | URL, init?: RequestInit): Promise<Response>", "Выполняет асинхронный HTTP/REST запрос.", 84),
        new("setTimeout", "setTimeout", CompletionKind.Method, "number", "setTimeout(handler: () => void, timeout?: number): number", "Отложенный вызов функции через timeout мс.", 72),
        new("setInterval", "setInterval", CompletionKind.Method, "number", "setInterval(handler: () => void, timeout?: number): number", "Периодический вызов функции каждые timeout мс.", 70),
        new("requestAnimationFrame", "requestAnimationFrame", CompletionKind.Method, "number", "requestAnimationFrame(callback: FrameRequestCallback): number", "Вызов функции перед следующей перерисовкой кадра (60/120 FPS).", 70),
        new("Promise", "Promise", CompletionKind.Class, "Promise<T>", "class Promise<T>", "Представляет результат асинхронной операции.", 76),
        new("JSON", "JSON", CompletionKind.Class, "JSON", "var JSON: JSON", "Парсинг и сериализация JSON (JSON.parse / JSON.stringify).", 76),
        new("Math", "Math", CompletionKind.Class, "Math", "var Math: Math", "Математические константы и функции.", 74),
        new("Object", "Object", CompletionKind.Class, "ObjectConstructor", "var Object: ObjectConstructor", "Работа со свойствами и ключами объектов.", 74),
        new("Array", "Array", CompletionKind.Class, "ArrayConstructor", "var Array: ArrayConstructor", "Конструктор и утилиты массивов (Array.isArray, Array.from).", 74),
        new("Map", "Map", CompletionKind.Class, "Map<K, V>", "class Map<K, V>", "Коллекция пар ключ-значение с сохранением порядка вставки.", 70),
        new("Set", "Set", CompletionKind.Class, "Set<T>", "class Set<T>", "Множество уникальных значений.", 70),
        new("async", "async", CompletionKind.Keyword, "keyword", "async function / arrow", null, 45),
        new("await", "await", CompletionKind.Keyword, "keyword", "await promise", null, 45),
        new("const", "const", CompletionKind.Keyword, "keyword", "const identifier = value", null, 50),
        new("let", "let", CompletionKind.Keyword, "keyword", "let identifier = value", null, 48),
        new("function", "function", CompletionKind.Keyword, "keyword", "function name(params) { ... }", null, 48),
        new("export", "export", CompletionKind.Keyword, "keyword", "export declaration", null, 45),
        new("import", "import", CompletionKind.Keyword, "keyword", "import { ... } from '...'", null, 45),
        new("interface", "interface", CompletionKind.Keyword, "keyword", "interface Name { ... } (TypeScript)", null, 46),
        new("type", "type", CompletionKind.Keyword, "keyword", "type Alias = ... (TypeScript)", null, 46),
        new("return", "return", CompletionKind.Keyword, "keyword", "return expression;", null, 45),
        new("try", "try {\n  $0\n} catch (err) {\n  \n}", CompletionKind.Snippet, "snippet", "Блок try / catch", "Обработка исключений JS/TS.", 52),
        new("clg", "console.log($0);", CompletionKind.Snippet, "snippet", "console.log(...);", "Быстрый вывод в консоль.", 65)
    ];

    private static readonly Dictionary<string, WebSymbolSpec[]> ObjectMemberSpecs = new(StringComparer.Ordinal)
    {
        ["console"] =
        [
            new("log", "log", CompletionKind.Method, "void", "console.log(...data: any[]): void", "Выводит сообщение в консоль.", 100),
            new("error", "error", CompletionKind.Method, "void", "console.error(...data: any[]): void", "Выводит сообщение об ошибке в stderr/консоль.", 96),
            new("warn", "warn", CompletionKind.Method, "void", "console.warn(...data: any[]): void", "Выводит предупреждение.", 94),
            new("info", "info", CompletionKind.Method, "void", "console.info(...data: any[]): void", "Информационный лог.", 90),
            new("table", "table", CompletionKind.Method, "void", "console.table(tabularData: any): void", "Форматирует массив/объект в виде таблицы.", 88),
            new("time", "time", CompletionKind.Method, "void", "console.time(label?: string): void", "Запускает таймер профилирования.", 84),
            new("timeEnd", "timeEnd", CompletionKind.Method, "void", "console.timeEnd(label?: string): void", "Останавливает таймер и выводит время.", 84)
        ],
        ["document"] =
        [
            new("querySelector", "querySelector", CompletionKind.Method, "Element | null", "document.querySelector<E extends Element>(selectors: string): E | null", "Возвращает первый DOM-элемент по CSS-селектору.", 100),
            new("querySelectorAll", "querySelectorAll", CompletionKind.Method, "NodeListOf<Element>", "document.querySelectorAll<E extends Element>(selectors: string): NodeListOf<E>", "Возвращает все элементы по CSS-селектору.", 96),
            new("getElementById", "getElementById", CompletionKind.Method, "HTMLElement | null", "document.getElementById(elementId: string): HTMLElement | null", "Поиск DOM-элемента по атрибуту id.", 96),
            new("createElement", "createElement", CompletionKind.Method, "HTMLElement", "document.createElement(tagName: string): HTMLElement", "Создаёт новый HTML-элемент.", 94),
            new("addEventListener", "addEventListener", CompletionKind.Method, "void", "document.addEventListener(type: string, listener: EventListener): void", "Подписывается на событие документа.", 92),
            new("body", "body", CompletionKind.Property, "HTMLElement", "document.body: HTMLElement", "Тело HTML-документа <body>.", 88)
        ],
        ["JSON"] =
        [
            new("parse", "parse", CompletionKind.Method, "any", "JSON.parse(text: string): any", "Десериализует JSON-строку в объект JavaScript.", 100),
            new("stringify", "stringify", CompletionKind.Method, "string", "JSON.stringify(value: any, replacer?: any, space?: number): string", "Сериализует значение в JSON-строку.", 100)
        ],
        ["Math"] =
        [
            new("max", "max", CompletionKind.Method, "number", "Math.max(...values: number[]): number", "Наибольшее из переданных чисел.", 96),
            new("min", "min", CompletionKind.Method, "number", "Math.min(...values: number[]): number", "Наименьшее из переданных чисел.", 96),
            new("round", "round", CompletionKind.Method, "number", "Math.round(x: number): number", "Округление до ближайшего целого.", 94),
            new("floor", "floor", CompletionKind.Method, "number", "Math.floor(x: number): number", "Округление вниз.", 94),
            new("ceil", "ceil", CompletionKind.Method, "number", "Math.ceil(x: number): number", "Округление вверх.", 92),
            new("abs", "abs", CompletionKind.Method, "number", "Math.abs(x: number): number", "Модуль числа.", 92),
            new("random", "random", CompletionKind.Method, "number", "Math.random(): number", "Псевдослучайное число в диапазоне [0, 1).", 90),
            new("PI", "PI", CompletionKind.Property, "number", "Math.PI: number (3.14159265...)", "Число Пи.", 88)
        ],
        ["Object"] =
        [
            new("keys", "keys", CompletionKind.Method, "string[]", "Object.keys(o: object): string[]", "Массив собственных перечисляемых ключей объекта.", 98),
            new("values", "values", CompletionKind.Method, "T[]", "Object.values<T>(o: Record<string, T>): T[]", "Массив значений свойств объекта.", 96),
            new("entries", "entries", CompletionKind.Method, "[string, T][]", "Object.entries<T>(o: Record<string, T>): [string, T][]", "Массив пар [ключ, значение] объекта.", 96),
            new("assign", "assign", CompletionKind.Method, "T & U", "Object.assign<T, U>(target: T, source: U): T & U", "Копирует свойства из source в target.", 90)
        ]
    };

    private static readonly WebSymbolSpec[] CommonInstanceMembers =
    [
        new("map", "map", CompletionKind.Method, "U[]", "Array<T>.map<U>(callbackfn: (value: T, index: number) => U): U[]", "Преобразует каждый элемент массива в новый массив.", 92),
        new("filter", "filter", CompletionKind.Method, "T[]", "Array<T>.filter(predicate: (value: T, index: number) => boolean): T[]", "Фильтрует элементы массива по условию.", 92),
        new("find", "find", CompletionKind.Method, "T | undefined", "Array<T>.find(predicate: (value: T) => boolean): T | undefined", "Возвращает первый подходящий элемент.", 90),
        new("forEach", "forEach", CompletionKind.Method, "void", "Array<T>.forEach(callbackfn: (value: T, index: number) => void): void", "Выполняет функцию для каждого элемента.", 88),
        new("reduce", "reduce", CompletionKind.Method, "U", "Array<T>.reduce<U>(callbackfn: (acc: U, cur: T) => U, initialValue: U): U", "Сворачивает массив в одно итоговое значение.", 86),
        new("includes", "includes", CompletionKind.Method, "boolean", "includes(searchElement: any): boolean", "Проверяет наличие элемента в массиве или подстроки в строке.", 88),
        new("push", "push", CompletionKind.Method, "number", "Array<T>.push(...items: T[]): number", "Добавляет элементы в конец массива.", 86),
        new("slice", "slice", CompletionKind.Method, "T[] | string", "slice(start?: number, end?: number)", "Возвращает копию среза массива или строки.", 84),
        new("length", "length", CompletionKind.Property, "number", "length: number", "Длина массива или строки.", 94),
        new("trim", "trim", CompletionKind.Method, "string", "String.trim(): string", "Удаляет пробельные символы по краям строки.", 84),
        new("split", "split", CompletionKind.Method, "string[]", "String.split(separator: string | RegExp): string[]", "Разбивает строку на массив подстрок.", 84),
        new("replace", "replace", CompletionKind.Method, "string", "String.replace(searchValue: string | RegExp, replaceValue: string): string", "Заменяет совпадение в строке.", 84),
        new("then", "then", CompletionKind.Method, "Promise<U>", "Promise<T>.then<U>(onfulfilled?: (value: T) => U): Promise<U>", "Подписка на успешное завершение Promise.", 90),
        new("catch", "catch", CompletionKind.Method, "Promise<T>", "Promise<T>.catch(onrejected?: (reason: any) => any): Promise<T>", "Обработка ошибки Promise.", 88),
        new("finally", "finally", CompletionKind.Method, "Promise<T>", "Promise<T>.finally(onfinally?: () => void): Promise<T>", "Финализатор Promise.", 84),
        new("addEventListener", "addEventListener", CompletionKind.Method, "void", "EventTarget.addEventListener(type: string, listener: EventListener): void", "Подписывается на DOM-событие элемента.", 86)
    ];

    private static readonly (string Tag, string Desc, bool SelfClosing)[] HtmlTags =
    [
        ("div", "Блочный контейнер <div>", false),
        ("section", "Семантическая секция документа <section>", false),
        ("header", "Шапка страницы или секции <header>", false),
        ("footer", "Подвал страницы или секции <footer>", false),
        ("main", "Основное содержимое страницы <main>", false),
        ("nav", "Навигационный блок <nav>", false),
        ("article", "Независимая карточка / статья <article>", false),
        ("aside", "Боковая панель <aside>", false),
        ("h1", "Заголовок первого уровня <h1>", false),
        ("h2", "Заголовок второго уровня <h2>", false),
        ("h3", "Заголовок третьего уровня <h3>", false),
        ("p", "Текстовый абзац <p>", false),
        ("span", "Строчный контейнер <span>", false),
        ("a", "Гиперссылка <a href=\"...\">", false),
        ("button", "Интерактивная кнопка <button>", false),
        ("input", "Поле ввода <input />", true),
        ("textarea", "Многострочное поле текста <textarea>", false),
        ("select", "Выпадающий список <select>", false),
        ("option", "Элемент списка <option>", false),
        ("form", "Интерактивная форма <form>", false),
        ("label", "Подпись к полю формы <label>", false),
        ("img", "Изображение <img src=\"...\" />", true),
        ("svg", "Векторная графика <svg>", false),
        ("canvas", "Холст 2D / WebGL рендеринга <canvas>", false),
        ("ul", "Маркированный список <ul>", false),
        ("ol", "Нумерованный список <ol>", false),
        ("li", "Элемент списка <li>", false),
        ("script", "Скрипт JavaScript / TypeScript <script>", false),
        ("style", "Встроенные CSS-стили <style>", false)
    ];

    private static readonly (string Prop, string ValuesHint, string Desc)[] CssProperties =
    [
        ("display", "flex | grid | block | inline-flex | none", "Модель отображения элемента"),
        ("flex-direction", "row | column | row-reverse | column-reverse", "Направление главной оси Flex-контейнера"),
        ("justify-content", "center | space-between | flex-start | flex-end", "Выравнивание вдоль главной оси"),
        ("align-items", "center | stretch | flex-start | flex-end | baseline", "Выравнивание по поперечной оси"),
        ("gap", "8px | 12px | 16px | 1rem", "Отступы между строками и колонками Flex/Grid"),
        ("grid-template-columns", "repeat(3, 1fr) | 240px 1fr", "Шаблон колонок CSS Grid"),
        ("grid-template-rows", "auto 1fr auto", "Шаблон строк CSS Grid"),
        ("position", "relative | absolute | fixed | sticky", "Режим позиционирования элемента"),
        ("inset", "0 | 12px", "Сокращение для top / right / bottom / left"),
        ("z-index", "10 | 100 | 999", "Порядок наложения слоёв по оси Z"),
        ("width", "100% | auto | fit-content", "Ширина элемента"),
        ("height", "100% | 100vh | auto", "Высота элемента"),
        ("max-width", "1200px | 100%", "Максимальная ширина элемента"),
        ("min-height", "100vh | 0", "Минимальная высота элемента"),
        ("padding", "12px 16px", "Внутренние отступы элемента"),
        ("margin", "0 auto", "Внешние отступы элемента"),
        ("background", "rgba(24, 24, 24, 0.65) | linear-gradient(...)", "Фон или градиент элемента"),
        ("backdrop-filter", "blur(24px) saturate(140%)", "Размытие и эффект жидкого стекла фона за элементом"),
        ("color", "#f2f2f2 | rgba(255,255,255,0.85)", "Цвет текста элемента"),
        ("font-family", "'Inter', system-ui, sans-serif", "Семейство шрифтов"),
        ("font-size", "13px | 0.875rem | 1rem", "Размер шрифта"),
        ("font-weight", "400 | 500 | 600 | 700", "Насыщенность шрифта"),
        ("line-height", "1.5 | 20px", "Межстрочный интервал"),
        ("letter-spacing", "0.04em | 1.2px", "Межбуквенное расстояние"),
        ("border", "1px solid rgba(255, 255, 255, 0.18)", "Граница элемента"),
        ("border-radius", "12px | 22px | 999px", "Скругление углов элемента"),
        ("box-shadow", "0 16px 40px rgba(0, 0, 0, 0.45)", "Тень блока"),
        ("opacity", "1 | 0.65 | 0", "Прозрачность элемента (0..1)"),
        ("transform", "translateY(-1px) | scale(0.98)", "2D/3D трансформация элемента"),
        ("transition", "all 180ms cubic-bezier(0.2, 0.8, 0.2, 1)", "Плавный анимационный переход"),
        ("overflow", "hidden | auto | scroll", "Поведение при переполнении контента"),
        ("cursor", "pointer | default | grab", "Форма курсора мыши"),
        ("user-select", "none | text", "Управление выделением текста")
    ];

    private static readonly Dictionary<string, string[]> CssValueMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["display"] = ["flex", "grid", "inline-flex", "block", "inline-block", "none"],
        ["flex-direction"] = ["row", "column", "row-reverse", "column-reverse"],
        ["justify-content"] = ["center", "space-between", "space-around", "space-evenly", "flex-start", "flex-end"],
        ["align-items"] = ["center", "stretch", "flex-start", "flex-end", "baseline"],
        ["position"] = ["relative", "absolute", "fixed", "sticky", "static"],
        ["overflow"] = ["hidden", "auto", "scroll", "visible"],
        ["cursor"] = ["pointer", "default", "grab", "text", "not-allowed"],
        ["backdrop-filter"] = ["blur(24px)", "blur(16px) saturate(140%)", "none"]
    };

    public IReadOnlyList<LanguageId> SupportedLanguages { get; } =
    [
        LanguageId.TypeScript,
        LanguageId.TypeScriptReact,
        LanguageId.JavaScript,
        LanguageId.JavaScriptReact,
        LanguageId.Html,
        LanguageId.Css,
        LanguageId.Scss,
        LanguageId.Json
    ];

    public string EngineName => "Zoon Web Language Engine (TS/HTML/CSS/JSON)";

    [GeneratedRegex(@"\b(?:function|const|let|var|class|interface|type)\s+([A-Za-z_$][\w$]*)", RegexOptions.Compiled)]
    private static partial Regex JsSymbolDeclRegex();

    [GeneratedRegex(@"\bfunction\s+([A-Za-z_$][\w$]*)\s*\(([^)]*)\)", RegexOptions.Compiled)]
    private static partial Regex JsFunctionSigRegex();

    public Task<IReadOnlyList<DiagnosticItem>> AnalyzeAsync(
        string filePath,
        string content,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        var diags = new List<DiagnosticItem>();

        if (language == LanguageId.Json)
        {
            try
            {
                using var _ = JsonDocument.Parse(content);
            }
            catch (JsonException ex)
            {
                diags.Add(new DiagnosticItem(
                    filePath,
                    Math.Max(1, (int)(ex.LineNumber ?? 0) + 1),
                    Math.Max(1, (int)(ex.BytePositionInLine ?? 0) + 1),
                    DiagnosticSeverity.Error,
                    "JSON001",
                    ex.Message,
                    EngineName));
            }
            return Task.FromResult<IReadOnlyList<DiagnosticItem>>(diags);
        }

        if (language is LanguageId.TypeScript or LanguageId.TypeScriptReact or LanguageId.JavaScript
            or LanguageId.JavaScriptReact or LanguageId.Css or LanguageId.Scss)
        {
            var openBraces = 0;
            var lastOpenLine = 1;
            var line = 1;
            for (var i = 0; i < content.Length; i++)
            {
                var c = content[i];
                if (c == '\n') line++;
                else if (c == '{') { openBraces++; lastOpenLine = line; }
                else if (c == '}')
                {
                    if (openBraces == 0)
                    {
                        diags.Add(new DiagnosticItem(filePath, line, 1, DiagnosticSeverity.Error, "WEB002", "Лишняя закрывающая скобка '}'", EngineName));
                    }
                    else openBraces--;
                }
            }

            if (openBraces > 0)
            {
                diags.Add(new DiagnosticItem(filePath, lastOpenLine, 1, DiagnosticSeverity.Error, "WEB001", "Незакрытый блок '{'", EngineName));
            }
        }

        return Task.FromResult<IReadOnlyList<DiagnosticItem>>(diags);
    }

    public Task<IReadOnlyList<CompletionSuggestion>> GetCompletionsAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        caretOffset = Math.Clamp(caretOffset, 0, content.Length);
        var lineStart = content.LastIndexOf('\n', Math.Max(0, caretOffset - 1)) + 1;
        var lineBeforeCaret = content[lineStart..caretOffset];

        // 1. CSS / SCSS properties & post-colon values
        if (language is LanguageId.Css or LanguageId.Scss)
        {
            var cssValMatch = Regex.Match(lineBeforeCaret, @"^\s*([A-Za-z-]+)\s*:\s*([A-Za-z0-9#(-]*)$");
            if (cssValMatch.Success)
            {
                var propName = cssValMatch.Groups[1].Value;
                var valPrefix = cssValMatch.Groups[2].Value;
                var repStart = caretOffset - valPrefix.Length;
                var repLen = valPrefix.Length;

                var values = CssValueMap.TryGetValue(propName, out var mapped)
                    ? mapped
                    : ["inherit", "initial", "unset", "var(--$0)", "rgba(255, 255, 255, 0.12)"];

                var valItems = values.Select(v => new CompletionSuggestion(
                    v.Replace("$0", "", StringComparison.Ordinal),
                    v.EndsWith(';') ? v : $"{v};",
                    CompletionKind.Property,
                    $"{propName}: {v};",
                    $"Значение CSS-свойства {propName}",
                    ShortType: "CSS value",
                    BasePriority: 95,
                    ReplaceStartOffset: repStart,
                    ReplaceLength: repLen)).ToList();

                return Task.FromResult<IReadOnlyList<CompletionSuggestion>>(
                    CompletionMatcher.FilterAndRank(valItems, valPrefix, maxItems: 30).Select(r => r.Suggestion).ToList());
            }

            var (cssPrefix, cssStart) = ExtractCssToken(content, caretOffset);
            var cssRepLen = caretOffset - cssStart;
            var propItems = CssProperties.Select(p => new CompletionSuggestion(
                p.Prop,
                $"{p.Prop}: $0;",
                CompletionKind.CssProperty,
                $"{p.Prop}: {p.ValuesHint}",
                p.Desc,
                ShortType: "CSS",
                BasePriority: 85,
                ReplaceStartOffset: cssStart,
                ReplaceLength: cssRepLen)).ToList();

            return Task.FromResult<IReadOnlyList<CompletionSuggestion>>(
                CompletionMatcher.FilterAndRank(propItems, cssPrefix, maxItems: 60).Select(r => r.Suggestion).ToList());
        }

        // 2. HTML / JSX Tag opening '<tag'
        var tagOpenMatch = Regex.Match(lineBeforeCaret, @"<([A-Za-z0-9]*)$");
        if (tagOpenMatch.Success && language is LanguageId.Html or LanguageId.TypeScriptReact or LanguageId.JavaScriptReact)
        {
            var tagPrefix = tagOpenMatch.Groups[1].Value;
            var repStart = caretOffset - tagPrefix.Length;
            var repLen = tagPrefix.Length;

            var tagSuggestions = HtmlTags.Select(t => new CompletionSuggestion(
                t.Tag,
                t.SelfClosing ? $"{t.Tag} $0/>" : $"{t.Tag}>$0</{t.Tag}>",
                CompletionKind.Tag,
                t.SelfClosing ? $"<{t.Tag} />" : $"<{t.Tag}>...</{t.Tag}>",
                t.Desc,
                ShortType: "HTML5",
                BasePriority: 88,
                ReplaceStartOffset: repStart,
                ReplaceLength: repLen)).ToList();

            // Include local React components (PascalCase declarations)
            foreach (Match m in JsSymbolDeclRegex().Matches(content))
            {
                var sym = m.Groups[1].Value;
                if (sym.Length > 0 && char.IsUpper(sym[0]) && tagSuggestions.All(t => t.Label != sym))
                {
                    tagSuggestions.Add(new CompletionSuggestion(
                        sym,
                        $"{sym} $0/>",
                        CompletionKind.Class,
                        $"<{sym} />",
                        "React / TSX компонент текущего файла",
                        ShortType: "Component",
                        BasePriority: 98,
                        ReplaceStartOffset: repStart,
                        ReplaceLength: repLen));
                }
            }

            return Task.FromResult<IReadOnlyList<CompletionSuggestion>>(
                CompletionMatcher.FilterAndRank(tagSuggestions, tagPrefix, maxItems: 60).Select(r => r.Suggestion).ToList());
        }

        // 3. JS / TS Member access after '.' (console.log, document.querySelector, items.map...)
        var dotMatch = Regex.Match(lineBeforeCaret, @"([A-Za-z_$][\w$]*)\s*\.\s*([A-Za-z_$0-9]*)$");
        if (dotMatch.Success && language is not LanguageId.Html)
        {
            var receiver = dotMatch.Groups[1].Value;
            var memberPrefix = dotMatch.Groups[2].Value;
            var repStart = caretOffset - memberPrefix.Length;
            var repLen = memberPrefix.Length;

            var sourceSpecs = ObjectMemberSpecs.TryGetValue(receiver, out var specific)
                ? specific
                : CommonInstanceMembers;

            var dotItems = sourceSpecs.Select(s => new CompletionSuggestion(
                s.Label,
                s.InsertText,
                s.Kind,
                s.Detail,
                s.Doc,
                ShortType: s.ShortType,
                BasePriority: s.Priority,
                ReplaceStartOffset: repStart,
                ReplaceLength: repLen)).ToList();

            return Task.FromResult<IReadOnlyList<CompletionSuggestion>>(
                CompletionMatcher.FilterAndRank(dotItems, memberPrefix, maxItems: 60).Select(r => r.Suggestion).ToList());
        }

        // 4. General JS / TS / HTML scope
        var (prefix, tokenStart) = ExtractJsToken(content, caretOffset);
        var replaceLen = caretOffset - tokenStart;
        var results = new Dictionary<string, CompletionSuggestion>(StringComparer.Ordinal);

        if (language == LanguageId.Html)
        {
            foreach (var t in HtmlTags)
            {
                results[t.Tag] = new CompletionSuggestion(
                    t.Tag,
                    t.SelfClosing ? $"<{t.Tag} $0/>" : $"<{t.Tag}>$0</{t.Tag}>",
                    CompletionKind.Tag,
                    $"<{t.Tag}>",
                    t.Desc,
                    ShortType: "tag",
                    BasePriority: 85,
                    ReplaceStartOffset: tokenStart,
                    ReplaceLength: replaceLen);
            }
        }
        else
        {
            // Local declarations first!
            foreach (Match m in JsSymbolDeclRegex().Matches(content))
            {
                var name = m.Groups[1].Value;
                if (name == prefix && content.IndexOf(name, StringComparison.Ordinal) == tokenStart) continue;
                var kind = char.IsUpper(name[0]) ? CompletionKind.Class : CompletionKind.Variable;
                results.TryAdd(name, new CompletionSuggestion(
                    name,
                    name,
                    kind,
                    $"Локальный символ '{name}'",
                    "Объявлено в текущем файле",
                    ShortType: kind == CompletionKind.Class ? "type/comp" : "local",
                    BasePriority: 100,
                    ReplaceStartOffset: tokenStart,
                    ReplaceLength: replaceLen));
            }

            foreach (var g in TsJsGlobals)
            {
                results.TryAdd(g.Label, new CompletionSuggestion(
                    g.Label,
                    g.InsertText,
                    g.Kind,
                    g.Detail,
                    g.Doc,
                    ShortType: g.ShortType,
                    BasePriority: g.Priority,
                    ReplaceStartOffset: tokenStart,
                    ReplaceLength: replaceLen));
            }
        }

        var ranked = CompletionMatcher.FilterAndRank(results.Values, prefix, maxItems: 80)
            .Select(r => r.Suggestion)
            .ToList();

        return Task.FromResult<IReadOnlyList<CompletionSuggestion>>(ranked);
    }

    public Task<SignatureHelpResult?> GetSignatureHelpAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        if (language is LanguageId.Html or LanguageId.Css or LanguageId.Scss or LanguageId.Json)
        {
            return Task.FromResult<SignatureHelpResult?>(null);
        }

        caretOffset = Math.Clamp(caretOffset, 0, content.Length);
        if (!Zoon.Lsp.CSharp.RoslynLanguageService.TryFindEnclosingCallSite(content, caretOffset, out var openParenOffset, out var activeParam))
        {
            return Task.FromResult<SignatureHelpResult?>(null);
        }

        var end = openParenOffset - 1;
        while (end >= 0 && char.IsWhiteSpace(content[end])) end--;
        if (end < 0) return Task.FromResult<SignatureHelpResult?>(null);
        var start = end;
        while (start >= 0 && (char.IsLetterOrDigit(content[start]) || content[start] is '_' or '$' or '.')) start--;
        var callee = content[(start + 1)..(end + 1)];

        var sigs = new List<SignatureInformation>();

        // Local JS/TS functions
        foreach (Match fm in JsFunctionSigRegex().Matches(content))
        {
            if (fm.Groups[1].Value == callee)
            {
                var rawParams = fm.Groups[2].Value;
                var prms = rawParams.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(p => new SignatureParameterInfo(p))
                    .ToList();
                sigs.Add(new SignatureInformation($"function {callee}({rawParams})", prms, "Функция текущего модуля"));
            }
        }

        // Built-in JS/React signatures
        var allBuiltIns = TsJsGlobals
            .Concat(ObjectMemberSpecs.Values.SelectMany(v => v))
            .Concat(CommonInstanceMembers);

        var bare = callee.Contains('.') ? callee[(callee.LastIndexOf('.') + 1)..] : callee;
        foreach (var spec in allBuiltIns.Where(s => s.Kind == CompletionKind.Method && (s.Label == callee || s.Label == bare)))
        {
            var openP = spec.Detail.IndexOf('(');
            var closeP = spec.Detail.LastIndexOf(')');
            if (openP >= 0 && closeP > openP)
            {
                var inner = spec.Detail[(openP + 1)..closeP];
                var prms = inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(p => new SignatureParameterInfo(p))
                    .ToList();
                if (sigs.All(s => s.Label != spec.Detail))
                {
                    sigs.Add(new SignatureInformation(spec.Detail, prms, spec.Doc));
                }
            }
        }

        return sigs.Count == 0
            ? Task.FromResult<SignatureHelpResult?>(null)
            : Task.FromResult<SignatureHelpResult?>(new SignatureHelpResult(sigs, 0, activeParam));
    }

    public Task<HoverResult?> GetHoverAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        var word = ExtractWordAt(content, caretOffset);
        if (string.IsNullOrEmpty(word)) return Task.FromResult<HoverResult?>(null);

        foreach (var spec in TsJsGlobals.Concat(ObjectMemberSpecs.Values.SelectMany(x => x)).Concat(CommonInstanceMembers))
        {
            if (spec.Label.Equals(word, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult<HoverResult?>(new HoverResult(spec.Detail, spec.Doc ?? spec.ShortType, EngineName));
            }
        }

        foreach (var css in CssProperties)
        {
            if (css.Prop.Equals(word, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult<HoverResult?>(new HoverResult($"{css.Prop}: {css.ValuesHint}", css.Desc, EngineName));
            }
        }

        foreach (Match m in JsSymbolDeclRegex().Matches(content))
        {
            if (m.Groups[1].Value == word)
            {
                var pos = CppLanguageService.OffsetToPosition(content, m.Index);
                return Task.FromResult<HoverResult?>(new HoverResult(
                    m.Value,
                    $"Определено в {Path.GetFileName(filePath)}:{pos.Line + 1}",
                    EngineName));
            }
        }

        return Task.FromResult<HoverResult?>(null);
    }

    public Task<DefinitionLocation?> GetDefinitionAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        var word = ExtractWordAt(content, caretOffset);
        if (string.IsNullOrEmpty(word)) return Task.FromResult<DefinitionLocation?>(null);

        foreach (Match m in JsSymbolDeclRegex().Matches(content))
        {
            if (m.Groups[1].Value == word)
            {
                var pos = CppLanguageService.OffsetToPosition(content, m.Groups[1].Index);
                return Task.FromResult<DefinitionLocation?>(new DefinitionLocation(filePath, pos.Line + 1, pos.Character + 1, word));
            }
        }

        return Task.FromResult<DefinitionLocation?>(null);
    }

    public Task<IReadOnlyList<QuickFixAction>> GetQuickFixesAsync(
        string filePath,
        string content,
        int caretOffset,
        IReadOnlyList<DiagnosticItem> diagnostics,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        var fixes = new List<QuickFixAction>();
        if (diagnostics.Any(d => d.Code == "WEB001"))
        {
            fixes.Add(new QuickFixAction("Закрыть блок '}' в конце файла", "WEB001", new TextEditPatch(content.Length, 0, "\n}")));
        }

        if (language is LanguageId.TypeScript or LanguageId.TypeScriptReact &&
            content.Contains("var ", StringComparison.Ordinal))
        {
            var idx = content.IndexOf("var ", StringComparison.Ordinal);
            fixes.Add(new QuickFixAction("Заменить 'var' на 'const'", "TS001", new TextEditPatch(idx, 3, "const")));
        }

        return Task.FromResult<IReadOnlyList<QuickFixAction>>(fixes);
    }

    private static (string Prefix, int Start) ExtractCssToken(string text, int offset)
    {
        offset = Math.Clamp(offset, 0, text.Length);
        var start = offset;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] is '-' or '_')) start--;
        return (text[start..offset], start);
    }

    private static (string Prefix, int Start) ExtractJsToken(string text, int offset)
    {
        offset = Math.Clamp(offset, 0, text.Length);
        var start = offset;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] is '_' or '$')) start--;
        return (text[start..offset], start);
    }

    private static string ExtractWordAt(string text, int offset)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        offset = Math.Clamp(offset, 0, text.Length - 1);
        var start = offset;
        var end = offset;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] is '_' or '-' or '$')) start--;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '-' or '$')) end++;
        return text[start..end];
    }
}
