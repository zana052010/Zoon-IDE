using System.Text.Json;
using System.Text.RegularExpressions;
using Zoon.Lsp.Client;
using Zoon.Lsp.Completion;
using Zoon.Lsp.Protocol;
using Zoon.Sdk.Models;

namespace Zoon.Lsp.Cpp;

/// <summary>
/// Языковой сервис C17 / C++20/23 уровня Visual Studio:
/// - Умное автодополнение #include &lt;...&gt;, #include "..." и директив препроцессора (#pragma once, #define);
/// - Точное разрешение пространств имён (std::, std::filesystem::, std::chrono::, std::ranges::, enum class ::) без дублирования префикса;
/// - Вывод типов локальных переменных и автодополнение членов через '.' и '-&gt;' (std::vector, std::string, map/unordered_map, smart pointers и пользовательские struct/class);
/// - Parameter Info (Signature Help) для стандартных и пользовательских функций C/C++;
/// - Интеграция с внешним clangd по LSP + мгновенный встроенный семантический индексер.
/// </summary>
public sealed partial class CppLanguageService : ILanguageIntelligenceProvider, IDisposable
{
    private sealed record CppStdEntry(
        string Name,
        string Header,
        CompletionKind Kind,
        string ShortType,
        string Signature,
        string Doc,
        bool IsCppOnly = true);

    private sealed record CppMemberSpec(
        string Name,
        CompletionKind Kind,
        string ReturnType,
        string Signature,
        string Doc);

    private static readonly (string Header, string Summary, bool IsC)[] StandardHeaders =
    [
        ("iostream", "Потоки ввода-вывода C++ (std::cout, std::cin, std::cerr)", false),
        ("vector", "Динамический массив std::vector<T>", false),
        ("string", "Строки std::string, std::getline, std::to_string", false),
        ("string_view", "Невладеющее представление строки std::string_view (C++17)", false),
        ("memory", "Умные указатели std::unique_ptr, std::shared_ptr, std::make_unique", false),
        ("unordered_map", "Хеш-таблица std::unordered_map<K, V> со средним O(1)", false),
        ("unordered_set", "Хеш-множество std::unordered_set<T>", false),
        ("map", "Упорядоченное дерево std::map<K, V>", false),
        ("set", "Упорядоченное множество std::set<T>", false),
        ("algorithm", "Алгоритмы STL: std::sort, std::find, std::clamp, std::min, std::max", false),
        ("ranges", "Алгоритмы и представления C++20 std::ranges / std::views", false),
        ("optional", "Опциональное значение std::optional<T>", false),
        ("variant", "Типобезопасное объединение std::variant<Ts...>", false),
        ("span", "Невладеющий срез массива std::span<T> (C++20)", false),
        ("array", "Фиксированный массив std::array<T, N>", false),
        ("deque", "Двусторонняя очередь std::deque<T>", false),
        ("queue", "Очередь FIFO std::queue<T> и std::priority_queue<T>", false),
        ("stack", "Стек LIFO std::stack<T>", false),
        ("fstream", "Файловые потоки std::ifstream и std::ofstream", false),
        ("sstream", "Строковые потоки std::stringstream", false),
        ("filesystem", "Работа с путями и файловой системой std::filesystem", false),
        ("chrono", "Высокоточные таймеры и время std::chrono", false),
        ("thread", "Многопоточность std::thread и std::jthread (C++20)", false),
        ("mutex", "Мьютексы std::mutex, std::lock_guard, std::unique_lock", false),
        ("atomic", "Атомарные операции std::atomic<T>", false),
        ("format", "Форматирование строк std::format (C++20)", false),
        ("print", "Форматированный вывод std::print / std::println (C++23)", false),
        ("functional", "Функциональные объекты std::function и std::bind", false),
        ("utility", "std::move, std::forward, std::pair, std::swap", false),
        ("tuple", "Кортеж фиксированного размера std::tuple<Ts...>", false),
        ("numeric", "Численные алгоритмы std::accumulate, std::iota, std::gcd", false),
        ("cmath", "Математические функции std::sqrt, std::pow, std::sin, std::cos", false),
        ("cstdio", "C-ввод/вывод в пространстве std (printf, fopen)", false),
        ("cstdlib", "Управление памятью и конвертация (malloc, free, exit)", false),
        ("cstdint", "Целые типы фиксированной ширины (uint32_t, int64_t, uint8_t)", false),
        ("stdexcept", "Стандартные исключения std::runtime_error, std::invalid_argument", false),
        ("limits", "Пределы числовых типов std::numeric_limits<T>", false),
        ("cassert", "Макрос отладочной проверки assert(...)", false),
        ("stdio.h", "Стандартный ввод-вывод C (printf, snprintf, fopen, fgets)", true),
        ("stdlib.h", "Аллокация памяти и утилиты C (malloc, calloc, realloc, free, atoi)", true),
        ("string.h", "Строки и память C (memcpy, memset, strlen, strcmp, strncpy)", true),
        ("stdint.h", "Целочисленные типы C99/C17 (int32_t, uint64_t, uint8_t)", true),
        ("stdbool.h", "Логический тип bool / true / false в C", true),
        ("stddef.h", "Базовые типы C (size_t, ptrdiff_t, NULL)", true),
        ("math.h", "Математическая библиотека C (sqrt, pow, fabs, floor, ceil)", true),
        ("time.h", "Дата и время C (time, clock, localtime)", true),
        ("errno.h", "Коды системных ошибок errno", true)
    ];

    private static readonly CppStdEntry[] StdNamespaceMembers =
    [
        new("cout", "iostream", CompletionKind.Variable, "ostream", "std::ostream std::cout", "Стандартный поток вывода в консоль (#include <iostream>)."),
        new("cin", "iostream", CompletionKind.Variable, "istream", "std::istream std::cin", "Стандартный поток ввода (#include <iostream>)."),
        new("cerr", "iostream", CompletionKind.Variable, "ostream", "std::ostream std::cerr", "Поток вывода ошибок без буферизации (#include <iostream>)."),
        new("endl", "iostream", CompletionKind.Method, "manip", "std::ostream& std::endl(std::ostream& os)", "Перевод строки с принудительным сбросом буфера flush."),
        new("flush", "iostream", CompletionKind.Method, "manip", "std::ostream& std::flush(std::ostream& os)", "Сброс буфера выходного потока."),
        new("getline", "string", CompletionKind.Method, "istream&", "std::istream& std::getline(std::istream& input, std::string& str)", "Считывает строку целиком до символа перевода строки."),
        new("vector", "vector", CompletionKind.Class, "<vector>", "template<class T> class std::vector", "Динамический массив с непрерывным хранением элементов в памяти."),
        new("string", "string", CompletionKind.Class, "<string>", "class std::string (std::basic_string<char>)", "Динамическая строка символов UTF-8 / ASCII."),
        new("string_view", "string_view", CompletionKind.Class, "<string_view>", "class std::string_view", "Лёгкое невладеющее представление строки (указатель + длина, 0 аллокаций)."),
        new("to_string", "string", CompletionKind.Method, "string", "std::string std::to_string(Arithmetic value)", "Преобразует число в std::string."),
        new("stoi", "string", CompletionKind.Method, "int", "int std::stoi(const std::string& str)", "Парсит целое число int из строки."),
        new("stod", "string", CompletionKind.Method, "double", "double std::stod(const std::string& str)", "Парсит число double из строки."),
        new("unique_ptr", "memory", CompletionKind.Class, "<memory>", "template<class T> class std::unique_ptr", "Умный указатель с единоличным владением ресурсом (RAII)."),
        new("make_unique", "memory", CompletionKind.Method, "unique_ptr<T>", "template<class T, class... Args> std::unique_ptr<T> std::make_unique(Args&&... args)", "Безопасно создаёт объект в куче и оборачивает в std::unique_ptr<T>."),
        new("shared_ptr", "memory", CompletionKind.Class, "<memory>", "template<class T> class std::shared_ptr", "Умный указатель с атомарным подсчётом ссылок."),
        new("make_shared", "memory", CompletionKind.Method, "shared_ptr<T>", "template<class T, class... Args> std::shared_ptr<T> std::make_shared(Args&&... args)", "Создаёт объект и контрольный блок за одну аллокацию памяти."),
        new("weak_ptr", "memory", CompletionKind.Class, "<memory>", "template<class T> class std::weak_ptr", "Слабая ссылка на объект под управлением std::shared_ptr."),
        new("unordered_map", "unordered_map", CompletionKind.Class, "<unordered_map>", "template<class Key, class T> class std::unordered_map", "Ассоциативная хеш-таблица ключ-значение со средним временем доступа O(1)."),
        new("unordered_set", "unordered_set", CompletionKind.Class, "<unordered_set>", "template<class Key> class std::unordered_set", "Хеш-множество уникальных ключей O(1)."),
        new("map", "map", CompletionKind.Class, "<map>", "template<class Key, class T> class std::map", "Упорядоченный словарь на красно-чёрном дереве O(log N)."),
        new("set", "set", CompletionKind.Class, "<set>", "template<class Key> class std::set", "Упорядоченное множество уникальных элементов O(log N)."),
        new("array", "array", CompletionKind.Class, "<array>", "template<class T, std::size_t N> struct std::array", "Статический массив фиксированного размера на стеке."),
        new("span", "span", CompletionKind.Class, "<span>", "template<class T> class std::span", "C++20 невладеющий вид на непрерывную последовательность элементов."),
        new("optional", "optional", CompletionKind.Class, "<optional>", "template<class T> class std::optional", "Контейнер, который может содержать значение T или быть пустым (std::nullopt)."),
        new("nullopt", "optional", CompletionKind.Variable, "nullopt_t", "inline constexpr std::nullopt_t std::nullopt", "Константа пустого состояния для std::optional."),
        new("variant", "variant", CompletionKind.Class, "<variant>", "template<class... Types> class std::variant", "Типобезопасное объединение (tagged union)."),
        new("pair", "utility", CompletionKind.Class, "<utility>", "template<class T1, class T2> struct std::pair", "Пара из двух значений first и second."),
        new("make_pair", "utility", CompletionKind.Method, "pair<T1,T2>", "std::pair<T1, T2> std::make_pair(T1&& a, T2&& b)", "Создаёт пару значений std::pair."),
        new("tuple", "tuple", CompletionKind.Class, "<tuple>", "template<class... Types> class std::tuple", "Кортеж произвольного числа элементов."),
        new("function", "functional", CompletionKind.Class, "<functional>", "template<class R, class... Args> class std::function<R(Args...)>", "Полиморфная обёртка вокруг вызываемого объекта / лямбды."),
        new("move", "utility", CompletionKind.Method, "T&&", "constexpr std::remove_reference_t<T>&& std::move(T&& t) noexcept", "Приводит выражение к rvalue-ссылке для перемещения ресурсов."),
        new("forward", "utility", CompletionKind.Method, "T&&", "constexpr T&& std::forward(std::remove_reference_t<T>& t) noexcept", "Идеальная передача категории значения в шаблонах."),
        new("swap", "utility", CompletionKind.Method, "void", "void std::swap(T& a, T& b) noexcept", "Обменивает значения двух переменных."),
        new("sort", "algorithm", CompletionKind.Method, "void", "void std::sort(RandomIt first, RandomIt last)", "Быстрая сортировка диапазона [first, last) за O(N log N)."),
        new("find", "algorithm", CompletionKind.Method, "InputIt", "InputIt std::find(InputIt first, InputIt last, const T& value)", "Линейный поиск элемента в диапазоне [first, last)."),
        new("find_if", "algorithm", CompletionKind.Method, "InputIt", "InputIt std::find_if(InputIt first, InputIt last, UnaryPred p)", "Поиск первого элемента, удовлетворяющего предикату."),
        new("min", "algorithm", CompletionKind.Method, "const T&", "constexpr const T& std::min(const T& a, const T& b)", "Возвращает меньшее из двух значений."),
        new("max", "algorithm", CompletionKind.Method, "const T&", "constexpr const T& std::max(const T& a, const T& b)", "Возвращает большее из двух значений."),
        new("clamp", "algorithm", CompletionKind.Method, "const T&", "constexpr const T& std::clamp(const T& v, const T& lo, const T& hi)", "Ограничивает значение v диапазоном [lo, hi]."),
        new("accumulate", "numeric", CompletionKind.Method, "T", "T std::accumulate(InputIt first, InputIt last, T init)", "Вычисляет сумму или свёртку элементов диапазона."),
        new("format", "format", CompletionKind.Method, "string", "std::string std::format(std::format_string<Args...> fmt, Args&&... args)", "Форматирование строк в стиле C++20."),
        new("println", "print", CompletionKind.Method, "void", "void std::println(std::format_string<Args...> fmt, Args&&... args)", "Форматированный вывод строки с переводом строки (C++23)."),
        new("ifstream", "fstream", CompletionKind.Class, "<fstream>", "class std::ifstream", "Файловый поток чтения."),
        new("ofstream", "fstream", CompletionKind.Class, "<fstream>", "class std::ofstream", "Файловый поток записи."),
        new("stringstream", "sstream", CompletionKind.Class, "<sstream>", "class std::stringstream", "Поток чтения и записи в строку в памяти."),
        new("thread", "thread", CompletionKind.Class, "<thread>", "class std::thread", "Поток выполнения ОС."),
        new("mutex", "mutex", CompletionKind.Class, "<mutex>", "class std::mutex", "Примитив взаимного исключения потоков."),
        new("lock_guard", "mutex", CompletionKind.Class, "<mutex>", "template<class Mutex> class std::lock_guard", "RAII-захват мьютекса на время жизни блока."),
        new("atomic", "atomic", CompletionKind.Class, "<atomic>", "template<class T> struct std::atomic", "Неблокирующий атомарный тип."),
        new("runtime_error", "stdexcept", CompletionKind.Class, "<stdexcept>", "class std::runtime_error : public std::exception", "Исключение ошибки времени выполнения."),
        new("filesystem", "filesystem", CompletionKind.Namespace, "namespace", "namespace std::filesystem", "Вложенное пространство имён работы с файловой системой."),
        new("chrono", "chrono", CompletionKind.Namespace, "namespace", "namespace std::chrono", "Вложенное пространство имён работы со временем."),
        new("ranges", "ranges", CompletionKind.Namespace, "namespace", "namespace std::ranges", "Пространство имён алгоритмов диапазонов C++20."),
        new("views", "ranges", CompletionKind.Namespace, "namespace", "namespace std::views", "Ленивые адаптеры диапазонов C++20 (filter, transform, take)."),
        new("size_t", "cstddef", CompletionKind.Class, "typedef", "using std::size_t = unsigned long", "Беззнаковый тип размера объектов в памяти.")
    ];

    private static readonly Dictionary<string, CppMemberSpec[]> SubNamespaceMembers = new(StringComparer.Ordinal)
    {
        ["std::filesystem"] =
        [
            new("path", CompletionKind.Class, "class", "class std::filesystem::path", "Кроссплатформенный путь к файлу или директории."),
            new("exists", CompletionKind.Method, "bool", "bool std::filesystem::exists(const path& p)", "Проверяет существование файла или папки."),
            new("is_directory", CompletionKind.Method, "bool", "bool std::filesystem::is_directory(const path& p)", "Проверяет, является ли путь директорией."),
            new("create_directories", CompletionKind.Method, "bool", "bool std::filesystem::create_directories(const path& p)", "Рекурсивно создаёт директории."),
            new("directory_iterator", CompletionKind.Class, "class", "class std::filesystem::directory_iterator", "Итератор по элементам директории."),
            new("current_path", CompletionKind.Method, "path", "path std::filesystem::current_path()", "Возвращает текущую рабочую директорию.")
        ],
        ["std::chrono"] =
        [
            new("steady_clock", CompletionKind.Class, "clock", "struct std::chrono::steady_clock", "Монотонные часы для точного замера интервалов времени."),
            new("system_clock", CompletionKind.Class, "clock", "struct std::chrono::system_clock", "Системные настенные часы реального времени."),
            new("milliseconds", CompletionKind.Class, "duration", "using std::chrono::milliseconds", "Интервал времени в миллисекундах."),
            new("microseconds", CompletionKind.Class, "duration", "using std::chrono::microseconds", "Интервал времени в микросекундах."),
            new("seconds", CompletionKind.Class, "duration", "using std::chrono::seconds", "Интервал времени в секундах."),
            new("duration_cast", CompletionKind.Method, "ToDuration", "ToDuration std::chrono::duration_cast<ToDuration>(const duration& d)", "Преобразует единицы измерения времени.")
        ],
        ["std::ranges"] =
        [
            new("sort", CompletionKind.Method, "iterator", "auto std::ranges::sort(Range&& r)", "Сортирует весь контейнер напрямую без begin()/end()."),
            new("find", CompletionKind.Method, "iterator", "auto std::ranges::find(Range&& r, const T& value)", "Ищет значение в контейнере."),
            new("find_if", CompletionKind.Method, "iterator", "auto std::ranges::find_if(Range&& r, Pred proj)", "Ищет элемент по предикату в контейнере."),
            new("for_each", CompletionKind.Method, "result", "auto std::ranges::for_each(Range&& r, Fun f)", "Применяет функцию к каждому элементу диапазона.")
        ]
    };

    private static readonly CppMemberSpec[] VectorMembers =
    [
        new("push_back", CompletionKind.Method, "void", "void push_back(const T& value)", "Добавляет копию или перемещает элемент в конец вектора."),
        new("emplace_back", CompletionKind.Method, "T&", "template<class... Args> T& emplace_back(Args&&... args)", "Конструирует элемент на месте в конце вектора без лишнего копирования."),
        new("pop_back", CompletionKind.Method, "void", "void pop_back()", "Удаляет последний элемент вектора."),
        new("size", CompletionKind.Method, "size_t", "size_t size() const noexcept", "Возвращает текущее количество элементов."),
        new("empty", CompletionKind.Method, "bool", "bool empty() const noexcept", "Возвращает true, если контейнер пуст."),
        new("clear", CompletionKind.Method, "void", "void clear() noexcept", "Удаляет все элементы контейнера (size становится 0)."),
        new("reserve", CompletionKind.Method, "void", "void reserve(size_t new_cap)", "Предварительно выделяет память минимум под new_cap элементов."),
        new("resize", CompletionKind.Method, "void", "void resize(size_t count)", "Изменяет количество элементов вектора до count."),
        new("front", CompletionKind.Method, "T&", "T& front()", "Возвращает ссылку на первый элемент."),
        new("back", CompletionKind.Method, "T&", "T& back()", "Возвращает ссылку на последний элемент."),
        new("at", CompletionKind.Method, "T&", "T& at(size_t pos)", "Доступ к элементу с проверкой выхода за границы (бросает std::out_of_range)."),
        new("data", CompletionKind.Method, "T*", "T* data() noexcept", "Возвращает сырой указатель на непрерывный массив в памяти."),
        new("begin", CompletionKind.Method, "iterator", "iterator begin() noexcept", "Итератор на начало контейнера."),
        new("end", CompletionKind.Method, "iterator", "iterator end() noexcept", "Итератор за последним элементом контейнера."),
        new("erase", CompletionKind.Method, "iterator", "iterator erase(const_iterator pos)", "Удаляет элемент или диапазон из вектора."),
        new("insert", CompletionKind.Method, "iterator", "iterator insert(const_iterator pos, const T& value)", "Вставляет элемент перед позицией pos.")
    ];

    private static readonly CppMemberSpec[] StringMembers =
    [
        new("size", CompletionKind.Method, "size_t", "size_t size() const noexcept", "Длина строки в байтах."),
        new("length", CompletionKind.Method, "size_t", "size_t length() const noexcept", "Длина строки в байтах."),
        new("empty", CompletionKind.Method, "bool", "bool empty() const noexcept", "Возвращает true, если строка пуста."),
        new("substr", CompletionKind.Method, "string", "std::string substr(size_t pos = 0, size_t count = npos) const", "Возвращает подстроку длины count начиная с индекса pos."),
        new("find", CompletionKind.Method, "size_t", "size_t find(std::string_view str, size_t pos = 0) const noexcept", "Ищет подстроку и возвращает индекс или std::string::npos."),
        new("contains", CompletionKind.Method, "bool", "bool contains(std::string_view sv) const noexcept", "Проверяет наличие подстроки (C++23)."),
        new("starts_with", CompletionKind.Method, "bool", "bool starts_with(std::string_view sv) const noexcept", "Проверяет, начинается ли строка с префикса (C++20)."),
        new("ends_with", CompletionKind.Method, "bool", "bool ends_with(std::string_view sv) const noexcept", "Проверяет, оканчивается ли строка суффиксом (C++20)."),
        new("c_str", CompletionKind.Method, "const char*", "const char* c_str() const noexcept", "Возвращает нуль-терминированный C-указатель const char*."),
        new("data", CompletionKind.Method, "char*", "char* data() noexcept", "Указатель на буфер символов строки."),
        new("append", CompletionKind.Method, "string&", "std::string& append(std::string_view sv)", "Дописывает символы в конец строки."),
        new("replace", CompletionKind.Method, "string&", "std::string& replace(size_t pos, size_t count, std::string_view sv)", "Заменяет участок строки."),
        new("clear", CompletionKind.Method, "void", "void clear() noexcept", "Очищает содержимое строки."),
        new("push_back", CompletionKind.Method, "void", "void push_back(char ch)", "Добавляет символ в конец строки.")
    ];

    private static readonly CppMemberSpec[] MapMembers =
    [
        new("find", CompletionKind.Method, "iterator", "iterator find(const Key& key)", "Ищет элемент по ключу; возвращает end(), если ключ не найден."),
        new("contains", CompletionKind.Method, "bool", "bool contains(const Key& key) const", "Возвращает true, если ключ присутствует в таблице (C++20)."),
        new("insert", CompletionKind.Method, "pair<it,bool>", "std::pair<iterator, bool> insert(const value_type& value)", "Вставляет пару ключ-значение."),
        new("emplace", CompletionKind.Method, "pair<it,bool>", "template<class... Args> std::pair<iterator, bool> emplace(Args&&... args)", "Конструирует элемент на месте."),
        new("try_emplace", CompletionKind.Method, "pair<it,bool>", "std::pair<iterator, bool> try_emplace(const Key& k, Args&&... args)", "Вставляет значение только если ключа ещё нет."),
        new("at", CompletionKind.Method, "T&", "T& at(const Key& key)", "Возвращает ссылку на значение по ключу с проверкой."),
        new("erase", CompletionKind.Method, "size_t", "size_t erase(const Key& key)", "Удаляет элемент по ключу."),
        new("size", CompletionKind.Method, "size_t", "size_t size() const noexcept", "Количество элементов в контейнере."),
        new("empty", CompletionKind.Method, "bool", "bool empty() const noexcept", "Возвращает true, если контейнер пуст."),
        new("clear", CompletionKind.Method, "void", "void clear() noexcept", "Очищает все элементы."),
        new("begin", CompletionKind.Method, "iterator", "iterator begin() noexcept", "Итератор на первый элемент."),
        new("end", CompletionKind.Method, "iterator", "iterator end() noexcept", "Итератор за последним элементом.")
    ];

    private static readonly CppMemberSpec[] OptionalMembers =
    [
        new("has_value", CompletionKind.Method, "bool", "constexpr bool has_value() const noexcept", "Проверяет, содержит ли std::optional значение."),
        new("value", CompletionKind.Method, "T&", "constexpr T& value()", "Возвращает содержащееся значение или бросает std::bad_optional_access."),
        new("value_or", CompletionKind.Method, "T", "template<class U> constexpr T value_or(U&& default_value) const", "Возвращает значение или переданный fallback по умолчанию."),
        new("reset", CompletionKind.Method, "void", "void reset() noexcept", "Уничтожает хранимое значение, делая optional пустым."),
        new("emplace", CompletionKind.Method, "T&", "template<class... Args> T& emplace(Args&&... args)", "Конструирует новое значение внутри optional.")
    ];

    private static readonly CppMemberSpec[] SmartPtrMembers =
    [
        new("get", CompletionKind.Method, "T*", "T* get() const noexcept", "Возвращает сырой указатель без передачи владения."),
        new("reset", CompletionKind.Method, "void", "void reset(T* ptr = nullptr) noexcept", "Освобождает текущий объект и захватывает новый указатель."),
        new("release", CompletionKind.Method, "T*", "T* release() noexcept", "Отдаёт сырой указатель вызывающему коду и обнуляет unique_ptr."),
        new("swap", CompletionKind.Method, "void", "void swap(smart_ptr& other) noexcept", "Обменивает указатели.")
    ];

    private static readonly (string Name, string ReturnType, string Signature, string[] Params, string Doc)[] BuiltInFunctions =
    [
        ("printf", "int", "int printf(const char* format, ...)", ["const char* format", "..."], "Форматированный вывод в stdout (<stdio.h>)."),
        ("snprintf", "int", "int snprintf(char* buffer, size_t bufsz, const char* format, ...)", ["char* buffer", "size_t bufsz", "const char* format", "..."], "Безопасная запись форматированной строки в буфер ограниченной длины."),
        ("fprintf", "int", "int fprintf(FILE* stream, const char* format, ...)", ["FILE* stream", "const char* format", "..."], "Форматированный вывод в файловый поток."),
        ("puts", "int", "int puts(const char* str)", ["const char* str"], "Выводит строку в stdout с переводом строки."),
        ("malloc", "void*", "void* malloc(size_t size)", ["size_t size"], "Выделяет блок неинициализированной памяти размера size байт."),
        ("calloc", "void*", "void* calloc(size_t num, size_t size)", ["size_t num", "size_t size"], "Выделяет обнулённый массив из num элементов по size байт."),
        ("realloc", "void*", "void* realloc(void* ptr, size_t new_size)", ["void* ptr", "size_t new_size"], "Изменяет размер ранее выделенного блока памяти."),
        ("free", "void", "void free(void* ptr)", ["void* ptr"], "Освобождает динамически выделенную память."),
        ("memcpy", "void*", "void* memcpy(void* dest, const void* src, size_t count)", ["void* dest", "const void* src", "size_t count"], "Копирует count байт из src в dest."),
        ("memset", "void*", "void* memset(void* dest, int ch, size_t count)", ["void* dest", "int ch", "size_t count"], "Заполняет count байт памяти значением ch."),
        ("strlen", "size_t", "size_t strlen(const char* str)", ["const char* str"], "Возвращает длину нуль-терминированной строки без '\\0'."),
        ("strcmp", "int", "int strcmp(const char* lhs, const char* rhs)", ["const char* lhs", "const char* rhs"], "Лексикографически сравнивает две C-строки."),
        ("fopen", "FILE*", "FILE* fopen(const char* filename, const char* mode)", ["const char* filename", "const char* mode"], "Открывает файл в указанном режиме (\"r\", \"w\", \"rb\", \"wb\")."),
        ("fclose", "int", "int fclose(FILE* stream)", ["FILE* stream"], "Закрывает файловый поток."),
        ("std::sort", "void", "void std::sort(RandomIt first, RandomIt last)", ["RandomIt first", "RandomIt last"], "Сортирует диапазон [first, last) за O(N log N)."),
        ("std::find", "InputIt", "InputIt std::find(InputIt first, InputIt last, const T& value)", ["InputIt first", "InputIt last", "const T& value"], "Ищет элемент value в диапазоне [first, last)."),
        ("std::clamp", "const T&", "constexpr const T& std::clamp(const T& v, const T& lo, const T& hi)", ["const T& v", "const T& lo", "const T& hi"], "Ограничивает значение v границами [lo, hi]."),
        ("std::getline", "istream&", "std::istream& std::getline(std::istream& input, std::string& str)", ["std::istream& input", "std::string& str"], "Считывает строку из потока в std::string.")
    ];

    private static readonly string[] CppKeywords =
    [
        "int", "void", "double", "float", "bool", "char", "long", "short", "unsigned", "signed", "size_t",
        "uint8_t", "uint16_t", "uint32_t", "uint64_t", "int8_t", "int16_t", "int32_t", "int64_t",
        "auto", "const", "constexpr", "consteval", "static", "inline", "extern", "volatile", "mutable",
        "struct", "class", "enum", "union", "typedef", "using", "namespace", "template", "typename", "concept", "requires",
        "public", "private", "protected", "virtual", "override", "final", "explicit", "noexcept", "operator",
        "if", "else", "for", "while", "do", "switch", "case", "default", "break", "continue", "return",
        "try", "catch", "throw", "new", "delete", "nullptr", "NULL", "true", "false", "this", "sizeof", "static_cast", "reinterpret_cast"
    ];

    private static readonly (string Prefix, string Template, string Summary, bool CppOnly)[] CppSnippets =
    [
        ("main", "int main(int argc, char* argv[]) {\n  $0\n  return 0;\n}", "Точка входа main(argc, argv)", false),
        ("for", "for (size_t i = 0; i < $0; ++i) {\n  \n}", "Классический цикл for по индексу", false),
        ("forr", "for (const auto& item : $0) {\n  \n}", "Range-based цикл for (C++11/20)", true),
        ("if", "if ($0) {\n  \n}", "Условный блок if", false),
        ("struct", "struct $0 {\n  \n};", "Объявление структуры struct", false),
        ("class", "class $0 {\npublic:\n  \nprivate:\n  \n};", "Объявление класса C++", true),
        ("coutl", "std::cout << $0 << '\\n';", "Быстрый вывод строки в std::cout", true)
    ];

    private LspClient? _clangdClient;
    private string? _clangdRoot;

    public IReadOnlyList<LanguageId> SupportedLanguages { get; } = [LanguageId.C, LanguageId.Cpp];
    public string EngineName => _clangdClient?.IsRunning == true ? "clangd (LSP)" : "Zoon C/C++20 Semantic Engine";

    [GeneratedRegex(@"^[ \t]*(?:template[ \t]*<[^>]+>[ \t]*\r?\n?[ \t]*)?(?:(?:inline|static|constexpr|consteval|virtual|explicit|extern)[ \t]+)*([A-Za-z_][\w:<>,*& \t]*?)[ \t]+([A-Za-z_]\w*)[ \t]*\(([^;{}()]*)\)[ \t]*(?:const[ \t]*)?(?:noexcept[ \t]*)?(?:\{|;)", RegexOptions.Compiled | RegexOptions.Multiline)]
    private static partial Regex FunctionSignatureRegex();

    [GeneratedRegex(@"\b(struct|class|enum(?:\s+class)?)\s+([A-Za-z_]\w*)", RegexOptions.Compiled)]
    private static partial Regex TypeDeclRegex();

    [GeneratedRegex(@"^\s*#\s*define\s+([A-Za-z_]\w*)", RegexOptions.Compiled | RegexOptions.Multiline)]
    private static partial Regex MacroDefineRegex();

    [GeneratedRegex(@"#\s*include\s*[<""]([^"">]+)[>""]", RegexOptions.Compiled)]
    private static partial Regex IncludeDirectiveRegex();

    [GeneratedRegex(@"^[ \t]*((?:std::)?(?:vector|string|string_view|unordered_map|map|unordered_set|set|optional|unique_ptr|shared_ptr|array|span|deque)(?:[ \t]*<[^;={}\r\n]+>)?|(?:const[ \t]+)?[A-Za-z_]\w*[ \t]*\*?)[ \t]+([A-Za-z_]\w*)[ \t]*(?:=|;|\(|\[|\{|:)", RegexOptions.Compiled | RegexOptions.Multiline)]
    private static partial Regex VariableDeclRegex();

    [GeneratedRegex(@"\bauto\s+&?\s*([A-Za-z_]\w*)\s*=\s*std::make_(?:unique|shared)\s*<\s*([A-Za-z_]\w*)\s*>", RegexOptions.Compiled)]
    private static partial Regex AutoMakeSmartPtrRegex();

    public static string EnsureCompileCommandsJson(string workspaceRoot, string compilerBinary = "clang++")
    {
        Directory.CreateDirectory(workspaceRoot);
        var outPath = Path.Combine(workspaceRoot, "compile_commands.json");

        var safeOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MaxRecursionDepth = 5,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        List<string> sources = [];
        try
        {
            sources = Directory.EnumerateFiles(workspaceRoot, "*.*", safeOpts)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}build{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .Where(f => f.EndsWith(".c", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".cc", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".cxx", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch
        {
            // Ignore inaccessible subdirectories
        }

        var entries = sources.Select(file =>
        {
            var isC = file.EndsWith(".c", StringComparison.OrdinalIgnoreCase);
            var std = isC ? "-std=c17" : "-std=c++20";
            return new
            {
                directory = workspaceRoot,
                command = $"{compilerBinary} {std} -Wall -c \"{file}\"",
                file
            };
        }).ToList();

        var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(outPath, json);
        return outPath;
    }

    public async Task<bool> TryConnectClangdAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        if (_clangdClient?.IsRunning == true && string.Equals(_clangdRoot, workspaceRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var clangd = FindExecutable("clangd");
        if (clangd is null || !Directory.Exists(workspaceRoot))
        {
            return false;
        }

        var ccJson = Path.Combine(workspaceRoot, "compile_commands.json");
        if (!File.Exists(ccJson))
        {
            EnsureCompileCommandsJson(workspaceRoot);
        }

        _clangdClient?.Dispose();
        _clangdClient = new LspClient("clangd", clangd, "--background-index=false", workspaceRoot);
        _clangdRoot = workspaceRoot;
        return await _clangdClient.StartAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DiagnosticItem>> AnalyzeAsync(
        string filePath,
        string content,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        if (_clangdClient?.IsRunning == true && !filePath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase))
        {
            await _clangdClient.SyncDocumentAsync(filePath, language == LanguageId.C ? "c" : "cpp", content, cancellationToken);
            var lspDiags = _clangdClient.GetLatestDiagnostics(filePath);
            if (lspDiags.Count > 0) return lspDiags;
        }

        var diags = new List<DiagnosticItem>();
        if (language == LanguageId.Cpp && content.Contains("std::cout", StringComparison.Ordinal) &&
            !content.Contains("<iostream>", StringComparison.Ordinal))
        {
            diags.Add(new DiagnosticItem(filePath, 1, 1, DiagnosticSeverity.Warning, "CPP001", "Используется std::cout без #include <iostream>", EngineName));
        }

        if (language == LanguageId.Cpp && content.Contains("std::vector", StringComparison.Ordinal) &&
            !content.Contains("<vector>", StringComparison.Ordinal))
        {
            diags.Add(new DiagnosticItem(filePath, 1, 1, DiagnosticSeverity.Warning, "CPP002", "Используется std::vector без #include <vector>", EngineName));
        }

        return diags;
    }

    public async Task<IReadOnlyList<CompletionSuggestion>> GetCompletionsAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        caretOffset = Math.Clamp(caretOffset, 0, content.Length);
        var isCpp = language == LanguageId.Cpp;
        var lineStart = content.LastIndexOf('\n', Math.Max(0, caretOffset - 1)) + 1;
        var lineBeforeCaret = content[lineStart..caretOffset];
        var nextChar = caretOffset < content.Length ? content[caretOffset] : '\0';

        // CONTEXT 1A: #include <header>
        var angleIncludeMatch = Regex.Match(lineBeforeCaret, @"^\s*#\s*include\s*<([^>]*)$");
        if (angleIncludeMatch.Success)
        {
            var headerPrefix = angleIncludeMatch.Groups[1].Value;
            var repStart = caretOffset - headerPrefix.Length;
            var repLen = headerPrefix.Length;
            var appendClose = nextChar != '>';

            var list = StandardHeaders
                .Where(h => isCpp || h.IsC)
                .Select(h => new CompletionSuggestion(
                    h.Header,
                    appendClose ? $"{h.Header}>" : h.Header,
                    CompletionKind.Header,
                    $"#include <{h.Header}>",
                    h.Summary,
                    ShortType: h.IsC ? "C header" : "C++ STL",
                    BasePriority: h.IsC == !isCpp ? 80 : 60,
                    ReplaceStartOffset: repStart,
                    ReplaceLength: repLen))
                .ToList();

            return CompletionMatcher.FilterAndRank(list, headerPrefix, maxItems: 60).Select(r => r.Suggestion).ToList();
        }

        // CONTEXT 1B: #include "local_header.h"
        var quoteIncludeMatch = Regex.Match(lineBeforeCaret, @"^\s*#\s*include\s*""([^""]*)$");
        if (quoteIncludeMatch.Success)
        {
            var localPrefix = quoteIncludeMatch.Groups[1].Value;
            var repStart = caretOffset - localPrefix.Length;
            var repLen = localPrefix.Length;
            var appendQuote = nextChar != '"';

            var localHeaders = DiscoverLocalHeaderFiles(filePath)
                .Select(rel => new CompletionSuggestion(
                    rel,
                    appendQuote ? $"{rel}\"" : rel,
                    CompletionKind.Header,
                    $"#include \"{rel}\"",
                    "Локальный заголовочный файл проекта",
                    ShortType: "local .h",
                    BasePriority: 95,
                    ReplaceStartOffset: repStart,
                    ReplaceLength: repLen))
                .ToList();

            return CompletionMatcher.FilterAndRank(localHeaders, localPrefix, maxItems: 50).Select(r => r.Suggestion).ToList();
        }

        // CONTEXT 1C: #preprocessor directives
        var preprocMatch = Regex.Match(lineBeforeCaret, @"^\s*#([A-Za-z_]*)$");
        if (preprocMatch.Success)
        {
            var dirPrefix = preprocMatch.Groups[1].Value;
            var hashStart = lineStart + lineBeforeCaret.IndexOf('#');
            var repLen = caretOffset - hashStart;

            var directives = new (string Label, string Insert, string Desc)[]
            {
                ("#include <...>", "#include <$0>", "Подключить системный заголовочный файл STL / libc"),
                ("#include \"...\"", "#include \"$0\"", "Подключить локальный заголовочный файл проекта"),
                ("#pragma once", "#pragma once", "Защита заголовочного файла от повторного включения"),
                ("#define", "#define $0", "Объявить макрос препроцессора"),
                ("#ifdef", "#ifdef $0\n\n#endif", "Условная компиляция: если макрос определён"),
                ("#ifndef", "#ifndef $0\n\n#endif", "Условная компиляция: если макрос НЕ определён"),
                ("#if", "#if $0\n\n#endif", "Условная компиляция по константному выражению"),
                ("#endif", "#endif", "Завершение условного блока препроцессора")
            };

            var items = directives.Select(d => new CompletionSuggestion(
                d.Label,
                d.Insert,
                CompletionKind.Keyword,
                d.Label,
                d.Desc,
                ShortType: "preproc",
                BasePriority: 90,
                ReplaceStartOffset: hashStart,
                ReplaceLength: repLen)).ToList();

            return CompletionMatcher.FilterAndRank(items, "#" + dirPrefix, maxItems: 20).Select(r => r.Suggestion).ToList();
        }

        // Try external clangd LSP if connected on a real file
        if (_clangdClient?.IsRunning == true && !filePath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase))
        {
            var pos = OffsetToPosition(content, caretOffset);
            await _clangdClient.SyncDocumentAsync(filePath, isCpp ? "cpp" : "c", content, cancellationToken);
            var lspItems = await _clangdClient.RequestCompletionAsync(filePath, pos, cancellationToken);
            if (lspItems.Count > 0)
            {
                var (_, tokStart) = ExtractSimpleWordPrefix(content, caretOffset);
                var tokPrefix = content[tokStart..caretOffset];
                var normalized = lspItems.Select(i => i with
                {
                    Label = i.Label.TrimStart(' '),
                    InsertText = CleanClangdInsertText(i.InsertText),
                    ReplaceStartOffset = tokStart,
                    ReplaceLength = caretOffset - tokStart
                });
                return CompletionMatcher.FilterAndRank(normalized, tokPrefix, maxItems: 80).Select(r => r.Suggestion).ToList();
            }
        }

        var includedHeaders = ParseIncludedHeaders(content);
        var combinedCode = LoadCombinedBufferWithLocalHeaders(filePath, content);

        // CONTEXT 2: Scope Resolution '::' (std::, std::filesystem::, std::chrono::, EnumName::)
        var scopeMatch = Regex.Match(lineBeforeCaret, @"([A-Za-z_]\w*(?:::[A-Za-z_]\w*)*)::([A-Za-z_0-9]*)$");
        if (isCpp && scopeMatch.Success)
        {
            var scopeQualifier = scopeMatch.Groups[1].Value;
            var memberPrefix = scopeMatch.Groups[2].Value;
            var repStart = caretOffset - memberPrefix.Length;
            var repLen = memberPrefix.Length;

            var scopedResults = new List<CompletionSuggestion>();

            if (scopeQualifier == "std")
            {
                foreach (var entry in StdNamespaceMembers)
                {
                    var isHeaderIncluded = includedHeaders.Contains(entry.Header);
                    scopedResults.Add(new CompletionSuggestion(
                        entry.Name,
                        entry.Name,
                        entry.Kind,
                        entry.Signature,
                        entry.Doc,
                        ShortType: entry.ShortType,
                        BasePriority: isHeaderIncluded ? 95 : 45,
                        ReplaceStartOffset: repStart,
                        ReplaceLength: repLen));
                }
            }
            else if (SubNamespaceMembers.TryGetValue(scopeQualifier, out var subList) ||
                     SubNamespaceMembers.TryGetValue($"std::{scopeQualifier}", out subList))
            {
                foreach (var sub in subList)
                {
                    scopedResults.Add(new CompletionSuggestion(
                        sub.Name,
                        sub.Name,
                        sub.Kind,
                        sub.Signature,
                        sub.Doc,
                        ShortType: sub.ReturnType,
                        BasePriority: 90,
                        ReplaceStartOffset: repStart,
                        ReplaceLength: repLen));
                }
            }
            else
            {
                // User enum class / struct static members
                foreach (var enumCase in ExtractEnumValues(combinedCode, scopeQualifier))
                {
                    scopedResults.Add(new CompletionSuggestion(
                        enumCase,
                        enumCase,
                        CompletionKind.Enum,
                        $"{scopeQualifier}::{enumCase}",
                        $"Элемент перечисления {scopeQualifier}",
                        ShortType: scopeQualifier,
                        BasePriority: 100,
                        ReplaceStartOffset: repStart,
                        ReplaceLength: repLen));
                }
            }

            return CompletionMatcher.FilterAndRank(scopedResults, memberPrefix, maxItems: 80).Select(r => r.Suggestion).ToList();
        }

        // CONTEXT 3: Member access '.' or '->' (vec.push_back, str.substr, ptr->run, myStruct.field)
        var memberAccessMatch = Regex.Match(lineBeforeCaret, @"([A-Za-z_]\w*)\s*(\.|->)\s*([A-Za-z_0-9]*)$");
        if (memberAccessMatch.Success)
        {
            var varName = memberAccessMatch.Groups[1].Value;
            var op = memberAccessMatch.Groups[2].Value;
            var memberPrefix = memberAccessMatch.Groups[3].Value;
            var repStart = caretOffset - memberPrefix.Length;
            var repLen = memberPrefix.Length;

            var memberList = ResolveVariableMembers(combinedCode, content, caretOffset, varName, op, repStart, repLen);
            if (memberList.Count > 0)
            {
                return CompletionMatcher.FilterAndRank(memberList, memberPrefix, maxItems: 80).Select(r => r.Suggestion).ToList();
            }
        }

        // CONTEXT 4: Global / Function Local Scope
        var (prefix, tokenStart) = ExtractSimpleWordPrefix(content, caretOffset);
        var replaceLength = caretOffset - tokenStart;
        var candidates = new Dictionary<string, CompletionSuggestion>(StringComparer.Ordinal);
        var hasUsingNamespaceStd = isCpp && Regex.IsMatch(content, @"\busing\s+namespace\s+std\s*;");

        // 4A. Local variables & function parameters before caret
        foreach (var (localName, localType) in ExtractLocalVariablesBeforeCaret(content, caretOffset))
        {
            if (localName == prefix && !IsDeclaredEarlierThanToken(content, localName, tokenStart))
            {
                continue;
            }

            candidates.TryAdd(localName, new CompletionSuggestion(
                localName,
                localName,
                CompletionKind.Variable,
                $"{localType} {localName}",
                "Локальная переменная или параметр функции",
                ShortType: localType,
                BasePriority: 110,
                ReplaceStartOffset: tokenStart,
                ReplaceLength: replaceLength));
        }

        // 4B. User functions in current file & local headers
        foreach (var fn in ExtractUserFunctions(combinedCode))
        {
            if (fn.Name is "if" or "for" or "while" or "switch") continue;
            candidates.TryAdd(fn.Name, new CompletionSuggestion(
                fn.Name,
                fn.Name,
                CompletionKind.Method,
                $"{fn.ReturnType} {fn.Name}({fn.ParamsText})",
                "Функция в текущем проекте",
                ShortType: fn.ReturnType,
                BasePriority: 92,
                ReplaceStartOffset: tokenStart,
                ReplaceLength: replaceLength));
        }

        // 4C. User structs / classes / enums & macros
        foreach (Match tm in TypeDeclRegex().Matches(combinedCode))
        {
            var kindWord = tm.Groups[1].Value;
            var typeName = tm.Groups[2].Value;
            var cKind = kindWord.StartsWith("enum", StringComparison.Ordinal) ? CompletionKind.Enum : CompletionKind.Class;
            candidates.TryAdd(typeName, new CompletionSuggestion(
                typeName,
                typeName,
                cKind,
                $"{kindWord} {typeName}",
                "Пользовательский тип в проекте",
                ShortType: kindWord,
                BasePriority: 88,
                ReplaceStartOffset: tokenStart,
                ReplaceLength: replaceLength));
        }

        foreach (Match mm in MacroDefineRegex().Matches(combinedCode))
        {
            var macroName = mm.Groups[1].Value;
            candidates.TryAdd(macroName, new CompletionSuggestion(
                macroName,
                macroName,
                CompletionKind.Property,
                $"#define {macroName}",
                "Макрос препроцессора",
                ShortType: "macro",
                BasePriority: 70,
                ReplaceStartOffset: tokenStart,
                ReplaceLength: replaceLength));
        }

        // 4D. 'std' namespace & STL symbols
        if (isCpp)
        {
            candidates.TryAdd("std", new CompletionSuggestion(
                "std",
                "std",
                CompletionKind.Namespace,
                "namespace std",
                "Стандартное пространство имён C++ STL.",
                ShortType: "namespace",
                BasePriority: 85,
                ReplaceStartOffset: tokenStart,
                ReplaceLength: replaceLength));

            foreach (var entry in StdNamespaceMembers)
            {
                var incBonus = includedHeaders.Contains(entry.Header) ? 28 : 0;
                if (hasUsingNamespaceStd)
                {
                    candidates.TryAdd(entry.Name, new CompletionSuggestion(
                        entry.Name,
                        entry.Name,
                        entry.Kind,
                        entry.Signature,
                        entry.Doc,
                        ShortType: entry.ShortType,
                        BasePriority: 60 + incBonus,
                        ReplaceStartOffset: tokenStart,
                        ReplaceLength: replaceLength));
                }
                else
                {
                    var qualified = $"std::{entry.Name}";
                    candidates.TryAdd(qualified, new CompletionSuggestion(
                        qualified,
                        qualified,
                        entry.Kind,
                        entry.Signature,
                        entry.Doc,
                        ShortType: entry.ShortType,
                        BasePriority: 48 + incBonus,
                        ReplaceStartOffset: tokenStart,
                        ReplaceLength: replaceLength));
                }
            }
        }

        // 4E. Standard C functions (printf, malloc, memcpy, fopen...)
        foreach (var (fnName, retType, sig, _, doc) in BuiltInFunctions)
        {
            if (fnName.StartsWith("std::", StringComparison.Ordinal) && !isCpp) continue;
            candidates.TryAdd(fnName, new CompletionSuggestion(
                fnName,
                fnName,
                CompletionKind.Method,
                sig,
                doc,
                ShortType: retType,
                BasePriority: isCpp ? 46 : 78,
                ReplaceStartOffset: tokenStart,
                ReplaceLength: replaceLength));
        }

        // 4F. Code snippets
        foreach (var (snipPrefix, template, summary, cppOnly) in CppSnippets)
        {
            if (cppOnly && !isCpp) continue;
            candidates[$"snip:{snipPrefix}"] = new CompletionSuggestion(
                snipPrefix,
                template,
                CompletionKind.Snippet,
                summary,
                $"Сниппет кода {(isCpp ? "C++" : "C")}:\n{template.Replace("$0", "|", StringComparison.Ordinal)}",
                ShortType: "snippet",
                BasePriority: 42,
                ReplaceStartOffset: tokenStart,
                ReplaceLength: replaceLength);
        }

        // 4G. C / C++ Keywords
        foreach (var kw in CppKeywords)
        {
            if (!isCpp && kw is "auto" or "constexpr" or "consteval" or "class" or "namespace" or "template" or "typename"
                or "concept" or "requires" or "public" or "private" or "protected" or "virtual" or "override" or "final"
                or "explicit" or "noexcept" or "operator" or "try" or "catch" or "throw" or "new" or "delete" or "nullptr"
                or "this" or "static_cast" or "reinterpret_cast" or "mutable" or "using")
            {
                continue;
            }

            candidates.TryAdd(kw, new CompletionSuggestion(
                kw,
                kw,
                CompletionKind.Keyword,
                $"Ключевое слово {(isCpp ? "C++" : "C")} '{kw}'",
                null,
                ShortType: "keyword",
                BasePriority: 18,
                ReplaceStartOffset: tokenStart,
                ReplaceLength: replaceLength));
        }

        var ranked = CompletionMatcher.FilterAndRank(candidates.Values, prefix, maxItems: 100)
            .Select(r => r.Suggestion)
            .ToList();

        return ranked;
    }

    public Task<SignatureHelpResult?> GetSignatureHelpAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        caretOffset = Math.Clamp(caretOffset, 0, content.Length);
        if (!Zoon.Lsp.CSharp.RoslynLanguageService.TryFindEnclosingCallSite(content, caretOffset, out var openParenOffset, out var activeParamIndex))
        {
            return Task.FromResult<SignatureHelpResult?>(null);
        }

        var callee = ExtractCalleeIdentifierBeforeParen(content, openParenOffset);
        if (string.IsNullOrWhiteSpace(callee))
        {
            return Task.FromResult<SignatureHelpResult?>(null);
        }

        var signatures = new List<SignatureInformation>();
        var combined = LoadCombinedBufferWithLocalHeaders(filePath, content);

        // 1. Check user-defined functions in file/headers
        foreach (var fn in ExtractUserFunctions(combined))
        {
            if (string.Equals(fn.Name, callee, StringComparison.Ordinal) ||
                callee.EndsWith("::" + fn.Name, StringComparison.Ordinal))
            {
                var paramList = SplitParameters(fn.ParamsText)
                    .Select(p => new SignatureParameterInfo(p))
                    .ToList();
                signatures.Add(new SignatureInformation($"{fn.ReturnType} {fn.Name}({fn.ParamsText})", paramList, "Функция текущего проекта"));
            }
        }

        // 2. Check standard C/C++ functions
        foreach (var (name, _, sig, prms, doc) in BuiltInFunctions)
        {
            if (string.Equals(name, callee, StringComparison.Ordinal) ||
                (name.StartsWith("std::", StringComparison.Ordinal) && string.Equals(name[5..], callee, StringComparison.Ordinal)))
            {
                var paramList = prms.Select(p => new SignatureParameterInfo(p)).ToList();
                signatures.Add(new SignatureInformation(sig, paramList, doc));
            }
        }

        // 3. Check common STL container methods (push_back, substr, find, at, resize, reserve...)
        var bareMethod = callee.Contains('.') ? callee[(callee.LastIndexOf('.') + 1)..]
            : callee.Contains("->", StringComparison.Ordinal) ? callee[(callee.LastIndexOf("->", StringComparison.Ordinal) + 2)..]
            : callee;

        foreach (var spec in VectorMembers.Concat(StringMembers).Concat(MapMembers).Concat(OptionalMembers))
        {
            if (string.Equals(spec.Name, bareMethod, StringComparison.Ordinal) &&
                signatures.All(s => s.Label != spec.Signature))
            {
                var openP = spec.Signature.IndexOf('(');
                var closeP = spec.Signature.LastIndexOf(')');
                var innerParams = openP >= 0 && closeP > openP ? spec.Signature[(openP + 1)..closeP] : string.Empty;
                var paramInfos = SplitParameters(innerParams).Select(p => new SignatureParameterInfo(p)).ToList();
                signatures.Add(new SignatureInformation(spec.Signature, paramInfos, spec.Doc));
            }
        }

        if (signatures.Count == 0)
        {
            return Task.FromResult<SignatureHelpResult?>(null);
        }

        return Task.FromResult<SignatureHelpResult?>(new SignatureHelpResult(signatures, 0, activeParamIndex));
    }

    public async Task<HoverResult?> GetHoverAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        if (_clangdClient?.IsRunning == true && !filePath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase))
        {
            var pos = OffsetToPosition(content, caretOffset);
            await _clangdClient.SyncDocumentAsync(filePath, language == LanguageId.C ? "c" : "cpp", content, cancellationToken);
            var hover = await _clangdClient.RequestHoverAsync(filePath, pos, cancellationToken);
            if (hover is not null) return hover;
        }

        var word = ExtractWordAt(content, caretOffset);
        if (string.IsNullOrEmpty(word)) return null;

        var stdHit = StdNamespaceMembers.FirstOrDefault(i => i.Name == word || $"std::{i.Name}" == word);
        if (stdHit is not null)
        {
            return new HoverResult(stdHit.Signature, $"{stdHit.Doc}\nЗаголовок: <{stdHit.Header}>", EngineName);
        }

        var cHit = BuiltInFunctions.FirstOrDefault(f => f.Name == word || f.Name == $"std::{word}");
        if (!string.IsNullOrEmpty(cHit.Name))
        {
            return new HoverResult(cHit.Signature, cHit.Doc, EngineName);
        }

        var combined = LoadCombinedBufferWithLocalHeaders(filePath, content);
        var userFn = ExtractUserFunctions(combined).FirstOrDefault(f => f.Name == word);
        if (userFn is not null)
        {
            return new HoverResult($"{userFn.ReturnType} {userFn.Name}({userFn.ParamsText})", "Пользовательская функция проекта", EngineName);
        }

        return null;
    }

    public async Task<DefinitionLocation?> GetDefinitionAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        if (_clangdClient?.IsRunning == true && !filePath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase))
        {
            var pos = OffsetToPosition(content, caretOffset);
            await _clangdClient.SyncDocumentAsync(filePath, language == LanguageId.C ? "c" : "cpp", content, cancellationToken);
            var def = await _clangdClient.RequestDefinitionAsync(filePath, pos, cancellationToken);
            if (def is not null) return def;
        }

        var word = ExtractWordAt(content, caretOffset);
        if (string.IsNullOrEmpty(word)) return null;

        foreach (Match m in FunctionSignatureRegex().Matches(content))
        {
            if (m.Groups[2].Value == word)
            {
                var pos = OffsetToPosition(content, m.Groups[2].Index);
                return new DefinitionLocation(filePath, pos.Line + 1, pos.Character + 1, word);
            }
        }

        foreach (Match m in TypeDeclRegex().Matches(content))
        {
            if (m.Groups[2].Value == word)
            {
                var pos = OffsetToPosition(content, m.Groups[2].Index);
                return new DefinitionLocation(filePath, pos.Line + 1, pos.Character + 1, word);
            }
        }

        return null;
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
        if (content.Contains("std::cout", StringComparison.Ordinal) && !content.Contains("<iostream>", StringComparison.Ordinal))
        {
            fixes.Add(new QuickFixAction("Добавить #include <iostream>", "CPP001", new TextEditPatch(0, 0, "#include <iostream>\n")));
        }
        if (content.Contains("std::vector", StringComparison.Ordinal) && !content.Contains("<vector>", StringComparison.Ordinal))
        {
            fixes.Add(new QuickFixAction("Добавить #include <vector>", "CPP002", new TextEditPatch(0, 0, "#include <vector>\n")));
        }
        return Task.FromResult<IReadOnlyList<QuickFixAction>>(fixes);
    }

    private static List<CompletionSuggestion> ResolveVariableMembers(
        string combinedCode,
        string activeContent,
        int caretOffset,
        string varName,
        string accessOp,
        int repStart,
        int repLen)
    {
        var rawType = InferVariableType(activeContent, caretOffset, varName);
        if (string.IsNullOrWhiteSpace(rawType))
        {
            return [];
        }

        IEnumerable<CppMemberSpec>? stdSpecs = null;
        string? derefUserType = null;

        if (accessOp == "." && (rawType.Contains("unique_ptr", StringComparison.Ordinal) || rawType.Contains("shared_ptr", StringComparison.Ordinal)))
        {
            stdSpecs = SmartPtrMembers;
        }
        else if (accessOp == "->" && (rawType.Contains("unique_ptr", StringComparison.Ordinal) || rawType.Contains("shared_ptr", StringComparison.Ordinal)))
        {
            var lt = rawType.IndexOf('<');
            var gt = rawType.LastIndexOf('>');
            if (lt >= 0 && gt > lt)
            {
                var inner = rawType[(lt + 1)..gt].Trim();
                stdSpecs = MapStdContainerSpecs(inner);
                if (stdSpecs is null) derefUserType = inner;
            }
        }
        else
        {
            stdSpecs = MapStdContainerSpecs(rawType);
            if (stdSpecs is null)
            {
                derefUserType = rawType.Replace("*", "", StringComparison.Ordinal).Replace("&", "", StringComparison.Ordinal).Replace("const", "", StringComparison.Ordinal).Trim();
            }
        }

        var list = new List<CompletionSuggestion>();
        if (stdSpecs is not null)
        {
            foreach (var m in stdSpecs)
            {
                list.Add(new CompletionSuggestion(
                    m.Name,
                    m.Name,
                    m.Kind,
                    m.Signature,
                    m.Doc,
                    ShortType: m.ReturnType,
                    BasePriority: 95,
                    ReplaceStartOffset: repStart,
                    ReplaceLength: repLen));
            }
            return list;
        }

        if (!string.IsNullOrWhiteSpace(derefUserType))
        {
            foreach (var m in ExtractStructOrClassMembers(combinedCode, derefUserType))
            {
                list.Add(new CompletionSuggestion(
                    m.Name,
                    m.Name,
                    m.Kind,
                    m.Signature,
                    m.Doc,
                    ShortType: m.ReturnType,
                    BasePriority: 96,
                    ReplaceStartOffset: repStart,
                    ReplaceLength: repLen));
            }
        }

        return list;
    }

    private static CppMemberSpec[]? MapStdContainerSpecs(string typeText)
    {
        if (typeText.Contains("vector", StringComparison.Ordinal) ||
            typeText.Contains("deque", StringComparison.Ordinal) ||
            typeText.Contains("array", StringComparison.Ordinal) ||
            typeText.Contains("span", StringComparison.Ordinal))
        {
            return VectorMembers;
        }

        if (typeText.Contains("string", StringComparison.Ordinal))
        {
            return StringMembers;
        }

        if (typeText.Contains("map", StringComparison.Ordinal) || typeText.Contains("set", StringComparison.Ordinal))
        {
            return MapMembers;
        }

        if (typeText.Contains("optional", StringComparison.Ordinal))
        {
            return OptionalMembers;
        }

        return null;
    }

    private static string? InferVariableType(string content, int caretOffset, string varName)
    {
        var slice = content[..Math.Clamp(caretOffset, 0, content.Length)];

        foreach (Match sm in AutoMakeSmartPtrRegex().Matches(slice))
        {
            if (sm.Groups[1].Value == varName)
            {
                return $"std::unique_ptr<{sm.Groups[2].Value}>";
            }
        }

        string? found = null;
        foreach (Match m in VariableDeclRegex().Matches(slice))
        {
            if (m.Groups[2].Value == varName)
            {
                var candidateType = m.Groups[1].Value.Trim();
                if (candidateType is not ("return" or "else" or "case" or "delete" or "throw"))
                {
                    found = candidateType;
                }
            }
        }

        return found;
    }

    private static IEnumerable<CppMemberSpec> ExtractStructOrClassMembers(string code, string typeName)
    {
        var results = new List<CppMemberSpec>();
        var pattern = $@"\b(?:struct|class)\s+{Regex.Escape(typeName)}\b[^{{]*\{{";
        var match = Regex.Match(code, pattern);
        if (!match.Success) return results;

        var bodyStart = match.Index + match.Length;
        var depth = 1;
        var idx = bodyStart;
        while (idx < code.Length && depth > 0)
        {
            if (code[idx] == '{') depth++;
            else if (code[idx] == '}') depth--;
            idx++;
        }

        var body = code[bodyStart..Math.Max(bodyStart, idx - 1)];

        // Methods inside struct/class
        foreach (Match fm in Regex.Matches(body, @"\b([A-Za-z_][\w:<>,*&]*)\s+([A-Za-z_]\w*)\s*\(([^)]*)\)"))
        {
            var ret = fm.Groups[1].Value.Trim();
            var name = fm.Groups[2].Value.Trim();
            if (name == typeName || ret is "if" or "for" or "while" or "switch" or "return") continue;
            var prms = fm.Groups[3].Value.Trim();
            results.Add(new CppMemberSpec(name, CompletionKind.Method, ret, $"{ret} {typeName}::{name}({prms})", $"Метод типа {typeName}"));
        }

        // Fields inside struct/class
        foreach (Match fld in Regex.Matches(body, @"^\s*([A-Za-z_][\w:<>,*&]*)\s+([A-Za-z_]\w*)\s*(?:=[^;]+)?;", RegexOptions.Multiline))
        {
            var fType = fld.Groups[1].Value.Trim();
            var fName = fld.Groups[2].Value.Trim();
            if (fType is "return" or "typedef" or "using" or "public" or "private" or "protected") continue;
            if (results.All(r => r.Name != fName))
            {
                results.Add(new CppMemberSpec(fName, CompletionKind.Field, fType, $"{fType} {typeName}::{fName}", $"Поле типа {typeName}"));
            }
        }

        return results;
    }

    private static IEnumerable<string> ExtractEnumValues(string code, string enumName)
    {
        var m = Regex.Match(code, $@"\benum(?:\s+class)?\s+{Regex.Escape(enumName)}\b[^{{]*\{{([^}}]*)\}}");
        if (!m.Success) yield break;

        foreach (var part in m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = part.Split('=')[0].Trim();
            if (!string.IsNullOrWhiteSpace(name) && Regex.IsMatch(name, @"^[A-Za-z_]\w*$"))
            {
                yield return name;
            }
        }
    }

    private sealed record ParsedCppFunc(string ReturnType, string Name, string ParamsText);

    private static List<ParsedCppFunc> ExtractUserFunctions(string code)
    {
        var list = new List<ParsedCppFunc>();
        foreach (Match m in FunctionSignatureRegex().Matches(code))
        {
            var ret = m.Groups[1].Value.Trim();
            var name = m.Groups[2].Value.Trim();
            var prms = m.Groups[3].Value.Trim();
            if (ret is "else" or "return" || name is "if" or "for" or "while" or "switch" or "catch")
            {
                continue;
            }

            if (list.All(f => f.Name != name))
            {
                list.Add(new ParsedCppFunc(ret, name, prms));
            }
        }
        return list;
    }

    private static IEnumerable<(string Name, string Type)> ExtractLocalVariablesBeforeCaret(string content, int caretOffset)
    {
        var slice = content[..Math.Clamp(caretOffset, 0, content.Length)];
        var lastBrace = slice.LastIndexOf('{');
        var searchStart = Math.Max(0, lastBrace > 80 ? lastBrace - 120 : 0);
        var localWindow = slice[searchStart..];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in VariableDeclRegex().Matches(localWindow))
        {
            var t = m.Groups[1].Value.Trim();
            var n = m.Groups[2].Value.Trim();
            if (t is "return" or "case" or "delete" or "throw" or "namespace" or "struct" or "class") continue;
            if (seen.Add(n))
            {
                yield return (n, t);
            }
        }
    }

    private static bool IsDeclaredEarlierThanToken(string content, string ident, int tokenStart)
    {
        if (tokenStart <= 0) return false;
        return Regex.IsMatch(content[..tokenStart], $@"\b{Regex.Escape(ident)}\b");
    }

    private static HashSet<string> ParseIncludedHeaders(string content)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in IncludeDirectiveRegex().Matches(content))
        {
            set.Add(Path.GetFileName(m.Groups[1].Value.Trim()));
        }
        return set;
    }

    private static List<string> DiscoverLocalHeaderFiles(string filePath)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(filePath) || filePath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase))
        {
            return list;
        }

        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return list;

            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 2,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            foreach (var f in Directory.EnumerateFiles(dir, "*.*", opts))
            {
                var ext = Path.GetExtension(f);
                if (ext.Equals(".h", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".hpp", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".hh", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(Path.GetRelativePath(dir, f).Replace('\\', '/'));
                    if (list.Count >= 40) break;
                }
            }
        }
        catch
        {
            // Ignore IO permission issues
        }

        return list;
    }

    private static string LoadCombinedBufferWithLocalHeaders(string filePath, string activeContent)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath))
        {
            return activeContent;
        }

        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (string.IsNullOrWhiteSpace(dir)) return activeContent;

            var sb = new System.Text.StringBuilder(activeContent.Length + 4096);
            foreach (Match m in IncludeDirectiveRegex().Matches(activeContent))
            {
                var rel = m.Groups[1].Value;
                var candidate = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(candidate) && new FileInfo(candidate).Length <= 64 * 1024)
                {
                    sb.AppendLine(File.ReadAllText(candidate));
                }
            }
            sb.Append(activeContent);
            return sb.ToString();
        }
        catch
        {
            return activeContent;
        }
    }

    private static string CleanClangdInsertText(string raw)
    {
        var trimmed = raw.TrimStart(' ', '•');
        var paren = trimmed.IndexOf('(');
        return paren > 0 && trimmed.EndsWith(')') && trimmed.Contains('$') ? trimmed[..paren] : trimmed;
    }

    private static string ExtractCalleeIdentifierBeforeParen(string text, int openParenOffset)
    {
        var end = openParenOffset - 1;
        while (end >= 0 && char.IsWhiteSpace(text[end])) end--;
        if (end < 0) return string.Empty;

        var start = end;
        while (start >= 0 && (char.IsLetterOrDigit(text[start]) || text[start] is '_' or ':' or '.' or '-' or '>'))
        {
            start--;
        }
        return text[(start + 1)..(end + 1)];
    }

    private static List<string> SplitParameters(string paramsText)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(paramsText) || paramsText.Trim() == "void")
        {
            return result;
        }

        var angleDepth = 0;
        var parenDepth = 0;
        var start = 0;
        for (var i = 0; i < paramsText.Length; i++)
        {
            var c = paramsText[i];
            if (c == '<') angleDepth++;
            else if (c == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (c == '(') parenDepth++;
            else if (c == ')') parenDepth = Math.Max(0, parenDepth - 1);
            else if (c == ',' && angleDepth == 0 && parenDepth == 0)
            {
                var seg = paramsText[start..i].Trim();
                if (!string.IsNullOrEmpty(seg)) result.Add(seg);
                start = i + 1;
            }
        }

        var tail = paramsText[start..].Trim();
        if (!string.IsNullOrEmpty(tail)) result.Add(tail);
        return result;
    }

    public static LspPosition OffsetToPosition(string content, int offset)
    {
        offset = Math.Clamp(offset, 0, content.Length);
        var line = 0;
        var col = 0;
        for (var i = 0; i < offset; i++)
        {
            if (content[i] == '\n') { line++; col = 0; }
            else col++;
        }
        return new LspPosition(line, col);
    }

    private static (string Prefix, int TokenStart) ExtractSimpleWordPrefix(string text, int offset)
    {
        offset = Math.Clamp(offset, 0, text.Length);
        var start = offset;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_'))
        {
            start--;
        }
        return (text[start..offset], start);
    }

    private static string ExtractWordAt(string text, int offset)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        offset = Math.Clamp(offset, 0, text.Length - 1);
        var start = offset;
        var end = offset;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_')) start--;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
        return text[start..end];
    }

    private static string? FindExecutable(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir, name);
            if (File.Exists(full)) return full;
            if (File.Exists(full + ".exe")) return full + ".exe";
        }
        return null;
    }

    public void Dispose()
    {
        _clangdClient?.Dispose();
    }
}
