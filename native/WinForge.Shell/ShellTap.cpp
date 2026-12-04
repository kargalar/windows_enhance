#include <windows.h>
#include <ocidl.h>
#include <commctrl.h>
#include <xamlom.h>
#include <windows.ui.xaml.hosting.desktopwindowxamlsource.h>
#undef GetCurrentTime
#include <winrt/base.h>
#include <winrt/Windows.Data.Json.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.UI.Core.h>
#include <winrt/Windows.UI.Text.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <winrt/Windows.UI.Xaml.Markup.h>
#include <winrt/Windows.UI.Xaml.Automation.h>
#include <winrt/Windows.UI.Xaml.Automation.Peers.h>
#include <winrt/Windows.UI.Xaml.Shapes.h>
#include <winrt/Windows.UI.Xaml.Data.h>
#include <winrt/Windows.UI.Xaml.Hosting.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <map>
#include <limits>
#include <mutex>
#include <set>
#include <string_view>
#include <thread>
#include <vector>
#include "BridgeProtocol.h"
#include "TaskbarGeometry.h"
#include "ExplorerCommandBar.h"
#include "ExplorerCommandBarLayout.h"

using namespace winrt;
using namespace Windows::Data::Json;
using namespace Windows::Foundation;
using namespace Windows::UI;
using namespace Windows::UI::Xaml;
using namespace Windows::UI::Xaml::Controls;
using namespace Windows::UI::Xaml::Media;

namespace winforge::shell {
using XamlValue = winrt::Windows::Foundation::IInspectable;
}
#include "TaskbarDockAnimation.h"
#include "TaskbarNetworkSpeed.h"
namespace winforge::shell {
struct PropertyOverride {
    XamlValue value{nullptr};
    bool updating{};
};
struct SavedProperty {
    DependencyProperty property{nullptr};
    XamlValue value{nullptr};
    Data::BindingBase binding{nullptr};
    std::wstring name;
    std::wstring desired;
    std::shared_ptr<PropertyOverride> overrideValue;
    int64_t callbackToken{};
};
struct Node {
    Panel quotaHost{nullptr};
    StackPanel quotaText{nullptr};
    std::wstring quotaContent;
    std::unique_ptr<TaskbarNetworkSpeed> networkSpeed;
    std::unique_ptr<ExplorerCommandBarState> explorer;
    InstanceHandle handle{};
    InstanceHandle parent{};
    std::wstring type;
    std::wstring name;
    weak_ref<FrameworkElement> element;
    std::vector<SavedProperty> saved;
    std::unique_ptr<TaskbarGeometry> geometry;
    std::unique_ptr<TaskbarDockAnimation> dock;
    ColumnDefinition iconColumn{nullptr};
    XamlValue originalIconColumnWidth{nullptr};
    double iconColumnWidth{};
    mutable HWND hostWindow{};
};
struct SnapshotNode {
    InstanceHandle parent{};
    std::wstring type;
    std::wstring name;
    std::wstring automationId;
    std::wstring accessibleName;
    double width{};
    double height{};
    double opacity{};
    std::wstring visibility;
    std::wstring text;
    std::wstring fill;
    Rect screenBounds{};
    HWND taskbarWindow{};
    double hostHeight{};
    bool dockAnimation{};
    double dockScale{1.0};
    bool operator==(SnapshotNode const&) const = default;
};

class Tap;
struct UiContext {
    std::map<HWND, std::unique_ptr<ExplorerCommandBarLayout>> explorerLayouts;
    Tap* owner{};
    HWND window{};
    LONG revision{-1};
    InstanceHandle lastSampled{};
    std::map<InstanceHandle, Node> nodes;
    JsonObject configuration{nullptr};
    JsonObject networkSpeed{nullptr};
    LONG networkSpeedRevision{};
};

class Tap : public implements<Tap, IObjectWithSite, IVisualTreeServiceCallback2> {
    com_ptr<IUnknown> site_;
    com_ptr<IXamlDiagnostics> diagnostics_;
    com_ptr<IVisualTreeService> service_;
    SharedSession session_;
    std::recursive_mutex lifetime_;
    std::atomic_bool stopped_{};
    std::mutex mutex_;
    std::mutex snapshotMutex_;
    std::map<DWORD, std::unique_ptr<UiContext>> contexts_;
    std::map<InstanceHandle, SnapshotNode> snapshot_;
    std::map<InstanceHandle, HWND> rootWindows_;
    std::set<InstanceHandle> ignoredHandles_;
    std::atomic_bool snapshotDirty_{true};
    static constexpr UINT_PTR TimerId = 1;
    static constexpr UINT PollMilliseconds = 200;

    static bool IsExcludedRootWindow(HWND window) noexcept {
        if (!window) return false;
        auto checkClass = [](HWND candidate) noexcept {
            if (!candidate) return false;
            wchar_t name[96]{};
            if (!GetClassNameW(candidate, name, static_cast<int>(std::size(name)))) return false;
            return wcscmp(name, L"XamlExplorerHostIslandWindow") == 0 ||
                wcscmp(name, L"MultitaskingViewFrame") == 0 ||
                wcscmp(name, L"TaskListThumbnailWnd") == 0 ||
                wcscmp(name, L"ForegroundStaging") == 0;
        };
        if (checkClass(window)) return true;
        auto root = GetAncestor(window, GA_ROOT);
        return root && root != window && checkClass(root);
    }

    static bool IsExcludedElementType(std::wstring_view type) noexcept {
        return type.starts_with(L"WindowsInternal.ComposableShell.Experiences.Switcher.") ||
            type.starts_with(L"WindowsInternal.ComposableShell.Experiences.TaskView.") ||
            type.starts_with(L"WindowsInternal.ComposableShell.Experiences.MultitaskingView.");
    }

    void RecordError(HRESULT result = E_FAIL, std::wstring const& message = {}) noexcept {
        std::lock_guard lock(lifetime_);
        if (auto header = session_.Get()) {
            wcsncpy_s(header->lastErrorMessage, message.c_str(), _TRUNCATE);
            InterlockedExchange(&header->lastError, result);
            InterlockedIncrement(&header->errors);
        }
    }

    static LRESULT CALLBACK WindowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam) noexcept {
        auto context = reinterpret_cast<UiContext*>(GetWindowLongPtrW(window, GWLP_USERDATA));
        if (message == WM_NCCREATE) {
            context = static_cast<UiContext*>(reinterpret_cast<CREATESTRUCTW*>(lParam)->lpCreateParams);
            SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(context));
        }
        if (message == WM_TIMER && context) { context->owner->Poll(*context); return 0; }
        if (message == WM_APP + 2 && context) {
            KillTimer(window, TimerId);
            context->explorerLayouts.clear();
            for (auto& [handle, node] : context->nodes) { (void)handle; context->owner->Restore(node); }
            context->nodes.clear();
            context->configuration = nullptr;
            context->window = nullptr;
            SetWindowLongPtrW(window, GWLP_USERDATA, 0);
            DestroyWindow(window);
            return 0;
        }
        if (message == WM_APP + 1 && context) {
            auto handle = static_cast<InstanceHandle>(wParam);
            auto found = context->nodes.find(handle);
            if (found != context->nodes.end()) { context->owner->Restore(found->second); context->nodes.erase(found); }
            return 0;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    UiContext& Context() {
        std::lock_guard lock(mutex_);
        auto thread = GetCurrentThreadId();
        auto& context = contexts_[thread];
        if (!context) {
            context = std::make_unique<UiContext>();
            context->owner = this;
            WNDCLASSW definition{};
            definition.lpfnWndProc = WindowProc;
            definition.hInstance = Module();
            definition.lpszClassName = L"WinForge.Shell.Diagnostics";
            RegisterClassW(&definition);
            context->window = CreateWindowExW(0, definition.lpszClassName, L"", 0, 0, 0, 0, 0,
                HWND_MESSAGE, nullptr, Module(), context.get());
            if (!context->window) throw_last_error();
            if (!SetTimer(context->window, TimerId, PollMilliseconds, nullptr)) throw_last_error();
        }
        return *context;
    }

    static HMODULE Module() {
        HMODULE module{};
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&WindowProc), &module);
        return module;
    }

    void RestoreProperty(FrameworkElement const& element, SavedProperty const& saved) {
        if (saved.overrideValue) element.UnregisterPropertyChangedCallback(saved.property, saved.callbackToken);
        if (saved.binding) element.SetBinding(saved.property, saved.binding);
        else if (saved.value == DependencyProperty::UnsetValue()) element.ClearValue(saved.property);
        else element.SetValue(saved.property, saved.value);
        InterlockedIncrement(&session_.Get()->restored);
    }

    static void RestoreIconColumn(Node& node) {
        if (!node.iconColumn) return;
        if (node.originalIconColumnWidth == DependencyProperty::UnsetValue()) node.iconColumn.ClearValue(ColumnDefinition::WidthProperty());
        else node.iconColumn.SetValue(ColumnDefinition::WidthProperty(), node.originalIconColumnWidth);
        node.iconColumn = nullptr;
        node.originalIconColumnWidth = nullptr;
        node.iconColumnWidth = 0;
    }

    void Restore(Node& node) noexcept {
        try {
            RemoveQuota(node);
            node.networkSpeed.reset();
            if (node.explorer) {
                com_ptr<::IInspectable> instance;
                // Closed tabs may already have released their diagnostics handle.
                if (SUCCEEDED(diagnostics_->GetIInspectableFromHandle(node.handle, instance.put())))
                    node.explorer->Restore(service_.get(), node.handle);
                else node.explorer->saved.clear();
            }
            node.dock.reset();
            RestoreIconColumn(node);
            auto element = node.element.get();
            if (!element) { node.saved.clear(); return; }
            for (auto iterator = node.saved.rbegin(); iterator != node.saved.rend(); ++iterator) {
                RestoreProperty(element, *iterator);
            }
            node.saved.clear();
            if (node.geometry) {
                if (!node.geometry->Restore()) RecordError(HRESULT_FROM_WIN32(GetLastError()));
                node.geometry.reset();
            }
        } catch (...) { RecordError(to_hresult()); }
    }

    static void RemoveQuota(Node& node) {
        if (node.quotaHost && node.quotaText) {
            uint32_t index{};
            if (node.quotaHost.Children().IndexOf(node.quotaText, index)) node.quotaHost.Children().RemoveAt(index);
        }
        node.quotaText = nullptr;
        node.quotaContent.clear();
        node.quotaHost = nullptr;
    }

    static Panel FindQuotaHost(DependencyObject const& parent, int depth = 0) {
        if (depth > 8) return nullptr;
        auto count = Media::VisualTreeHelper::GetChildrenCount(parent);
        for (int i = 0; i < count; ++i) {
            auto child = Media::VisualTreeHelper::GetChild(parent, i);
            if (auto grid = child.try_as<Grid>()) return grid;
            if (auto nested = FindQuotaHost(child, depth + 1)) return nested;
        }
        return nullptr;
    }

    static bool MatchIdentity(std::wstring const& selector, std::wstring const& actualType,
        std::wstring const& actualName, std::wstring const& automationId) {
        auto filter = selector.find(L"[AutomationId=");
        auto target = selector.substr(0, filter);
        if (filter != std::wstring::npos) {
            if (!selector.ends_with(L"]")) return false;
            auto expected = selector.substr(filter + 14, selector.size() - filter - 15);
            if (automationId != expected) return false;
        }
        auto hash = target.find(L'#');
        auto type = target.substr(0, hash);
        auto name = hash == std::wstring::npos ? L"" : target.substr(hash + 1);
        return (type.empty() || type == L"*" || type == actualType ||
            (actualType.size() > type.size() && actualType.ends_with(L"." + type))) &&
            (name.empty() || name == actualName);
    }

    bool Match(std::wstring const& selector, Node const& node) {
        if (selector.starts_with(L"@")) {
            wchar_t* end{};
            auto handle = wcstoull(selector.c_str() + 1, &end, 10);
            return end != selector.c_str() + 1 && !*end && handle == node.handle;
        }
        auto element = node.element.get();
        if (!element) return false;
        auto separator = selector.find(L' ');
        auto target = separator == std::wstring::npos ? selector : selector.substr(separator + 1);
        // Restrict an items panel to its nearest owning ItemsControl, excluding nested pinned grids.
        auto ownerFilter = target.find(L"[ItemsControl=");
        if (ownerFilter != std::wstring::npos) {
            if (!target.ends_with(L"]")) return false;
            auto ownerName = target.substr(ownerFilter + 14, target.size() - ownerFilter - 15);
            target = target.substr(0, ownerFilter);
            auto parent = Media::VisualTreeHelper::GetParent(element);
            ItemsControl owner{nullptr};
            while (parent && !owner) {
                owner = parent.try_as<ItemsControl>();
                if (!owner) parent = Media::VisualTreeHelper::GetParent(parent);
            }
            if (!owner || std::wstring(owner.Name()) != ownerName) return false;
        }
        if (!MatchIdentity(target, node.type, node.name, std::wstring(Automation::AutomationProperties::GetAutomationId(element)))) return false;
        if (separator == std::wstring::npos) return true;
        auto ancestorSelector = selector.substr(0, separator);
        std::lock_guard lock(mutex_);
        auto ancestor = node.parent;
        for (unsigned int depth = 0; ancestor && depth < 64; ++depth) {
            auto found = snapshot_.find(ancestor);
            if (found == snapshot_.end()) return false;
            auto const& parent = found->second;
            if (MatchIdentity(ancestorSelector, parent.type, parent.name, parent.automationId)) return true;
            ancestor = parent.parent;
        }
        return false;
    }

    static XamlValue Brush(std::wstring const& text) {
        if (text.size() != 7 && text.size() != 9) throw hresult_invalid_argument();
        if (text[0] != L'#') throw hresult_invalid_argument();
        wchar_t* end{};
        auto color = wcstoul(text.c_str() + 1, &end, 16);
        if (*end) throw hresult_invalid_argument();
        return SolidColorBrush(Color{static_cast<BYTE>(text.size() == 9 ? color >> 24 : 255),
            static_cast<BYTE>(color >> 16), static_cast<BYTE>(color >> 8), static_cast<BYTE>(color)});
    }

    static Thickness ThicknessValue(std::wstring const& text) {
        std::vector<double> values;
        std::size_t start = 0;
        while (start <= text.size()) {
            auto end = text.find(L',', start);
            auto item = text.substr(start, end == std::wstring::npos ? end : end - start);
            wchar_t* tail{};
            auto number = wcstod(item.c_str(), &tail);
            if (tail == item.c_str() || *tail || !std::isfinite(number)) throw hresult_invalid_argument();
            values.push_back(number);
            if (end == std::wstring::npos) break;
            start = end + 1;
        }
        if (values.size() == 1) return Thickness{values[0], values[0], values[0], values[0]};
        if (values.size() == 2) return Thickness{values[0], values[1], values[0], values[1]};
        if (values.size() == 4) return Thickness{values[0], values[1], values[2], values[3]};
        throw hresult_invalid_argument();
    }

    static std::pair<DependencyProperty, XamlValue> Property(FrameworkElement const& element,
        std::wstring const& name, std::wstring const& text) {
        DependencyProperty property{nullptr};
        XamlValue value{nullptr};
        if (name == L"Width") property = FrameworkElement::WidthProperty();
        else if (name == L"Height") property = FrameworkElement::HeightProperty();
        else if (name == L"MinWidth") property = FrameworkElement::MinWidthProperty();
        else if (name == L"MinHeight") property = FrameworkElement::MinHeightProperty();
        else if (name == L"MaxWidth") property = FrameworkElement::MaxWidthProperty();
        else if (name == L"MaxHeight") property = FrameworkElement::MaxHeightProperty();
        else if (name == L"Opacity") property = UIElement::OpacityProperty();
        if (property) {
            if (name == L"Width" && text == L"Auto")
                return {property, box_value(std::numeric_limits<double>::quiet_NaN())};
            wchar_t* end{};
            auto number = wcstod(text.c_str(), &end);
            if (end == text.c_str() || *end || !std::isfinite(number)) throw hresult_invalid_argument();
            value = box_value(number);
        } else if (name == L"Visibility") {
            property = UIElement::VisibilityProperty();
            if (text != L"Visible" && text != L"Collapsed") throw hresult_invalid_argument();
            value = box_value(text == L"Collapsed" ? Visibility::Collapsed : Visibility::Visible);
        } else if (name == L"Margin") {
            property = FrameworkElement::MarginProperty(); value = box_value(ThicknessValue(text));
        } else if (name == L"HorizontalAlignment" || name == L"HorizontalContentAlignment") {
            HorizontalAlignment alignment;
            if (text == L"Left") alignment = HorizontalAlignment::Left;
            else if (text == L"Center") alignment = HorizontalAlignment::Center;
            else if (text == L"Right") alignment = HorizontalAlignment::Right;
            else if (text == L"Stretch") alignment = HorizontalAlignment::Stretch;
            else throw hresult_invalid_argument();
            if (name == L"HorizontalAlignment") property = FrameworkElement::HorizontalAlignmentProperty();
            else if (element.try_as<Control>()) property = Control::HorizontalContentAlignmentProperty();
            value = box_value(alignment);
        } else if (name == L"VerticalAlignment" || name == L"VerticalContentAlignment") {
            VerticalAlignment alignment;
            if (text == L"Top") alignment = VerticalAlignment::Top;
            else if (text == L"Center") alignment = VerticalAlignment::Center;
            else if (text == L"Bottom") alignment = VerticalAlignment::Bottom;
            else if (text == L"Stretch") alignment = VerticalAlignment::Stretch;
            else throw hresult_invalid_argument();
            if (name == L"VerticalAlignment") property = FrameworkElement::VerticalAlignmentProperty();
            else if (element.try_as<Control>()) property = Control::VerticalContentAlignmentProperty();
            value = box_value(alignment);
        } else if (name == L"Background") {
            if (element.try_as<Border>()) property = Border::BackgroundProperty();
            else if (element.try_as<Panel>()) property = Panel::BackgroundProperty();
            else if (element.try_as<Control>()) property = Control::BackgroundProperty();
            value = Brush(text);
        } else if (name == L"Fill" || name == L"Stroke") {
            if (element.try_as<Shapes::Shape>()) property = name == L"Fill" ? Shapes::Shape::FillProperty() : Shapes::Shape::StrokeProperty();
            value = Brush(text);
        } else if (name == L"Foreground") {
            if (element.try_as<TextBlock>()) property = TextBlock::ForegroundProperty();
            else if (element.try_as<Control>()) property = Control::ForegroundProperty();
            value = Brush(text);
        } else if (name == L"Text" && element.try_as<TextBlock>()) {
            property = TextBlock::TextProperty(); value = box_value(hstring(text));
        } else if ((name == L"ItemWidth" || name == L"ItemHeight") && element.try_as<WrapGrid>()) {
            property = name == L"ItemWidth" ? WrapGrid::ItemWidthProperty() : WrapGrid::ItemHeightProperty();
            if (text != L"NaN") throw hresult_invalid_argument();
            value = box_value(std::numeric_limits<double>::quiet_NaN());
        } else if (name == L"MaximumRowsOrColumns" && element.try_as<WrapGrid>()) {
            property = WrapGrid::MaximumRowsOrColumnsProperty();
            size_t consumed{};
            auto count = std::stoi(text, &consumed);
            if (consumed != text.size() || count < 1 || count > 20) throw hresult_invalid_argument();
            value = box_value(count);
        } else if (name == L"Orientation" && element.try_as<WrapGrid>()) {
            property = WrapGrid::OrientationProperty();
            if (text != L"Horizontal" && text != L"Vertical") throw hresult_invalid_argument();
            value = box_value(text == L"Horizontal" ? Orientation::Horizontal : Orientation::Vertical);
        } else if (name == L"ItemsPanel" && element.try_as<ItemsControl>()) {
            property = ItemsControl::ItemsPanelProperty(); value = Markup::XamlReader::Load(text);
        } else if (name == L"CornerRadius") {
            if (element.try_as<Border>()) property = Border::CornerRadiusProperty();
            else if (element.try_as<Control>()) property = Control::CornerRadiusProperty();
            auto values = ThicknessValue(text);
            value = box_value(CornerRadius{values.Left, values.Top, values.Right, values.Bottom});
        } else if (name == L"Padding") {
            if (element.try_as<Border>()) property = Border::PaddingProperty();
            else if (element.try_as<Control>()) property = Control::PaddingProperty();
            value = box_value(ThicknessValue(text));
        }
        return {property, value};
    }

    void Apply(UiContext& context, Node& node) noexcept {
        try {
            if (node.explorer) {
                std::map<std::wstring, std::wstring> desired;
                if (context.configuration && context.configuration.GetNamedBoolean(L"active", false)) {
                    for (auto const& item : context.configuration.GetNamedArray(L"rules", JsonArray{})) {
                        auto rule = item.GetObject();
                        if (!MatchIdentity(std::wstring(rule.GetNamedString(L"selector")), node.type, node.name, L"")) continue;
                        for (auto const& pair : rule.GetNamedObject(L"properties")) desired[std::wstring(pair.Key())] = std::wstring(pair.Value().GetString());
                    }
                }
                node.explorer->Apply(service_.get(), node.handle, desired);
                UpdateSnapshot(node);
                return;
            }
            auto element = node.element.get();
            if (!element) return;
            if (!context.configuration || !context.configuration.GetNamedBoolean(L"active", false)) { Restore(node); return; }
            auto rules = context.configuration.GetNamedArray(L"rules", JsonArray{});
            std::map<std::wstring, std::wstring> desired;
            for (auto const& item : rules) {
                auto rule = item.GetObject();
                if (!Match(std::wstring(rule.GetNamedString(L"selector")), node)) continue;
                auto properties = rule.GetNamedObject(L"properties");
                for (auto const& pair : properties) {
                    desired[std::wstring(pair.Key())] = std::wstring(pair.Value().GetString());
                }
            }
            if (auto quota = desired.find(L"QuotaText"); quota != desired.end()) {
                if (node.type != L"Taskbar.TaskbarFrame") throw hresult_invalid_argument();
                if (!node.quotaText) {
                    node.quotaHost = FindQuotaHost(element);
                    if (!node.quotaHost) throw hresult_error(E_FAIL, L"Taskbar root panel not found");
                    node.quotaText = StackPanel();
                    node.quotaText.Name(L"WinForgeQuotaText");
                    node.quotaText.Orientation(Orientation::Horizontal);
                    node.quotaText.HorizontalAlignment(HorizontalAlignment::Left);
                    node.quotaText.VerticalAlignment(VerticalAlignment::Center);
                    node.quotaText.IsHitTestVisible(true);
                    node.quotaText.PointerPressed([](auto const&, auto const& args) { args.Handled(true); });
                    node.quotaText.PointerReleased([](auto const&, auto const& args) { args.Handled(true); });
                    if (auto grid = node.quotaHost.try_as<Grid>()) {
                        Grid::SetColumnSpan(node.quotaText, static_cast<int>(std::max(1u, grid.ColumnDefinitions().Size())));
                        Grid::SetRowSpan(node.quotaText, static_cast<int>(std::max(1u, grid.RowDefinitions().Size())));
                    }
                    Canvas::SetZIndex(node.quotaText, 1000);
                    node.quotaHost.Children().Append(node.quotaText);
                }
                if (node.quotaContent != quota->second) {
                    auto accounts = JsonArray::Parse(quota->second);
                    node.quotaText.Children().Clear();
                    uint32_t index = 0;
                    for (auto const& value : accounts) {
                        auto account = value.GetObject();
                        auto tile = Border();
                        tile.Name(L"WinForgeQuotaTile" + to_hstring(index++));
                        tile.Height(28);
                        tile.Margin(Thickness{0, 0, 4, 0});
                        tile.Padding(Thickness{4, 2, 6, 2});
                        tile.CornerRadius(CornerRadius{7, 7, 7, 7});
                        tile.Background(Brush(L"#F0181818").as<Media::Brush>());
                        tile.BorderBrush(Brush(L"#FF444444").as<Media::Brush>());
                        tile.BorderThickness(Thickness{1, 1, 1, 1});
                        auto row = StackPanel(); row.Orientation(Orientation::Horizontal);
                        auto accent = Border(); accent.Width(3); accent.CornerRadius(CornerRadius{2, 2, 2, 2});
                        accent.Margin(Thickness{0, 0, 4, 0});
                        accent.Background(Brush(std::wstring(account.GetNamedString(L"color"))).as<Media::Brush>());
                        row.Children().Append(accent);
                        auto badge = Border(); badge.Background(Brush(L"#FF3B3B3B").as<Media::Brush>());
                        badge.CornerRadius(CornerRadius{4, 4, 4, 4}); badge.Padding(Thickness{5, 2, 5, 2});
                        auto initials = TextBlock(); initials.Text(account.GetNamedString(L"initials")); initials.FontSize(11);
                        initials.FontWeight(Windows::UI::Text::FontWeights::SemiBold()); initials.Foreground(Brush(L"#FFFFFFFF").as<Media::Brush>());
                        badge.Child(initials); row.Children().Append(badge);
                        auto percent = TextBlock(); percent.Text(account.GetNamedString(L"percent")); percent.FontSize(13);
                        percent.FontWeight(Windows::UI::Text::FontWeights::SemiBold()); percent.Foreground(Brush(L"#FFFFFFFF").as<Media::Brush>());
                        percent.Margin(Thickness{5, 0, 5, 0}); percent.VerticalAlignment(VerticalAlignment::Center);
                        if (!account.GetNamedString(L"percent").empty()) row.Children().Append(percent);
                        auto separator = Border(); separator.Width(1); separator.Margin(Thickness{0, 4, 5, 4});
                        separator.Background(Brush(L"#FF555555").as<Media::Brush>());
                        if (!account.GetNamedString(L"percent").empty()) row.Children().Append(separator);
                        auto countdown = TextBlock(); countdown.Text(account.GetNamedString(L"countdown")); countdown.FontSize(10);
                        countdown.Margin(Thickness{4, 0, 0, 0}); countdown.Foreground(Brush(L"#FFFFFFFF").as<Media::Brush>()); countdown.VerticalAlignment(VerticalAlignment::Center); row.Children().Append(countdown);
                        tile.Child(row); node.quotaText.Children().Append(tile);
                    }
                    node.quotaContent = quota->second;
                }
                auto offset = desired.find(L"QuotaOffset");
                auto x = offset == desired.end() ? 160.0 : std::stod(offset->second);
                if (!std::isfinite(x) || x < 0 || x > 10000) throw hresult_invalid_argument();
                node.quotaText.Margin(Thickness{x, 0, 0, 0});
                desired.erase(quota);
                if (offset != desired.end()) desired.erase(offset);
            } else RemoveQuota(node);
            for (auto index = node.saved.size(); index > 0; --index) {
                auto iterator = node.saved.begin() + static_cast<std::ptrdiff_t>(index - 1);
                if (desired.contains(iterator->name)) continue;
                RestoreProperty(element, *iterator);
                node.saved.erase(iterator);
            }
            if (auto animation = desired.find(L"DockAnimation"); animation != desired.end()) {
                auto separator = animation->second.find(L',');
                if (separator == std::wstring::npos) throw hresult_invalid_argument();
                auto percent = std::stoi(animation->second.substr(0, separator));
                auto duration = std::stoi(animation->second.substr(separator + 1));
                if (percent < 105 || percent > 160 || duration < 50 || duration > 500) throw hresult_invalid_argument();
                auto factor = percent / 100.0;
                if (!node.dock || !node.dock->Matches(factor, duration)) {
                    node.dock.reset();
                    node.dock = std::make_unique<TaskbarDockAnimation>(element, factor, duration);
                    InterlockedIncrement(&session_.Get()->changed);
                }
                desired.erase(animation);
            } else node.dock.reset();
            if (auto width = desired.find(L"IconColumnWidth"); width != desired.end()) {
                auto pixels = std::stod(width->second);
                if (!std::isfinite(pixels) || pixels < 24 || pixels > 156) throw hresult_invalid_argument();
                auto grid = element.as<Grid>();
                if (!node.iconColumn && grid.ColumnDefinitions().Size() > 0) {
                    int index = 0;
                    for (auto const& child : grid.Children()) {
                        if (auto item = child.try_as<FrameworkElement>(); item && item.Name() == L"Icon") {
                            index = Grid::GetColumn(item);
                            break;
                        }
                    }
                    node.iconColumn = grid.ColumnDefinitions().GetAt(static_cast<uint32_t>(index));
                    node.originalIconColumnWidth = node.iconColumn.ReadLocalValue(ColumnDefinition::WidthProperty());
                }
                node.iconColumnWidth = pixels;
                if (node.iconColumn) node.iconColumn.Width(GridLength{pixels, GridUnitType::Pixel});
                desired.erase(width);
            } else RestoreIconColumn(node);
            if (node.type == L"Taskbar.TaskbarFrame" && desired.contains(L"Height")) {
                auto host = GetAncestor(HostWindow(node), GA_ROOT);
                wchar_t name[64]{};
                GetClassNameW(host, name, static_cast<int>(std::size(name)));
                if (wcscmp(name, L"Shell_TrayWnd") != 0 && wcscmp(name, L"Shell_SecondaryTrayWnd") != 0)
                    throw hresult_error(E_INVALIDARG);
                if (!node.geometry) node.geometry = std::make_unique<TaskbarGeometry>();
                if (!node.geometry->Update(host, std::stoi(desired.at(L"Height")))) {
                    auto error = GetLastError();
                    throw hresult_error(HRESULT_FROM_WIN32(error), hstring(node.geometry->DescribeDiagnostic()));
                }
            }
            for (auto const& [name, text] : desired) {
                auto saved = std::find_if(node.saved.begin(), node.saved.end(), [&](auto const& entry) { return entry.name == name; });
                if (saved != node.saved.end() && saved->desired == text) continue;
                auto [property, value] = Property(element, name, text);
                if (!property) { RecordError(E_NOTIMPL); continue; }
                if (saved == node.saved.end()) {
                    auto expression = element.GetBindingExpression(property);
                    node.saved.push_back({property, element.ReadLocalValue(property), expression ? expression.ParentBinding() : nullptr, name, text, nullptr, 0});
                    saved = std::prev(node.saved.end());
                } else saved->desired = text;
                // The shell writes clock text and cached widths again on every
                // refresh. Keep the override in that same UI transaction so a
                // native clock update cannot flash the default format.
                if (name == L"Text" || name == L"Width" || name == L"MinWidth") {
                    if (!saved->overrideValue) {
                        auto state = std::make_shared<PropertyOverride>();
                        auto owner = get_weak();
                        saved->overrideValue = state;
                        saved->callbackToken = element.RegisterPropertyChangedCallback(property,
                            [state, owner](DependencyObject const& sender, DependencyProperty const& changed) noexcept {
                                if (state->updating) return;
                                state->updating = true;
                                try { sender.SetValue(changed, state->value); }
                                catch (...) { if (auto tap = owner.get()) tap->RecordError(to_hresult()); }
                                state->updating = false;
                            });
                    }
                    saved->overrideValue->value = value;
                }
                element.SetValue(property, value);
                InterlockedIncrement(&session_.Get()->changed);
            }
            if (node.type == L"Taskbar.TaskbarFrame" && !desired.contains(L"Height") && node.geometry) {
                if (!node.geometry->Restore()) throw_last_error();
                node.geometry.reset();
            }
        } catch (hresult_error const& error) { RecordError(error.code(), std::wstring(error.message())); }
        catch (...) { RecordError(to_hresult()); }
    }

    void WriteSnapshot() {
        std::lock_guard serializationLock(snapshotMutex_);
        std::map<InstanceHandle, SnapshotNode> snapshot;
        {
            std::lock_guard lock(mutex_);
            snapshot = snapshot_;
        }
        // JSON construction can be costly. Explorer's XAML threads also take
        // mutex_ during visual tree updates and must stay free to process input.
        std::wstring serialized{L"["};
        std::size_t serializedNodes = 0;
        {
            for (auto const& [handle, entry] : snapshot) {
                JsonObject node;
                node.SetNamedValue(L"handle", JsonValue::CreateNumberValue(static_cast<double>(handle)));
                node.SetNamedValue(L"parent", JsonValue::CreateNumberValue(static_cast<double>(entry.parent)));
                node.SetNamedValue(L"type", JsonValue::CreateStringValue(entry.type));
                node.SetNamedValue(L"name", JsonValue::CreateStringValue(entry.name));
                node.SetNamedValue(L"automationId", JsonValue::CreateStringValue(entry.automationId));
                node.SetNamedValue(L"accessibleName", JsonValue::CreateStringValue(entry.accessibleName));
                node.SetNamedValue(L"width", JsonValue::CreateNumberValue(entry.width));
                node.SetNamedValue(L"height", JsonValue::CreateNumberValue(entry.height));
                node.SetNamedValue(L"opacity", JsonValue::CreateNumberValue(entry.opacity));
                node.SetNamedValue(L"visibility", JsonValue::CreateStringValue(entry.visibility));
                node.SetNamedValue(L"text", JsonValue::CreateStringValue(entry.text));
                node.SetNamedValue(L"fill", JsonValue::CreateStringValue(entry.fill));
                node.SetNamedValue(L"screenLeft", JsonValue::CreateNumberValue(entry.screenBounds.X));
                node.SetNamedValue(L"screenTop", JsonValue::CreateNumberValue(entry.screenBounds.Y));
                node.SetNamedValue(L"screenWidth", JsonValue::CreateNumberValue(entry.screenBounds.Width));
                node.SetNamedValue(L"screenHeight", JsonValue::CreateNumberValue(entry.screenBounds.Height));
                node.SetNamedValue(L"hostHeight", JsonValue::CreateNumberValue(entry.hostHeight));
                node.SetNamedValue(L"dockAnimation", JsonValue::CreateBooleanValue(entry.dockAnimation));
                node.SetNamedValue(L"dockScale", JsonValue::CreateNumberValue(entry.dockScale));
                auto text = node.Stringify();
                if (serialized.size() + text.size() + 2 >= (MappingBytes - SnapshotOffset) / sizeof(wchar_t)) break;
                if (serializedNodes != 0) serialized.push_back(L',');
                serialized.append(text.c_str(), text.size());
                if (++serializedNodes >= 4096) break;
            }
            session_.Get()->elements = static_cast<LONG>(snapshot.size());
        }
        serialized.push_back(L']');
        session_.Snapshot(serialized);
    }

    std::set<HWND> MissingSecondaryTaskbars() {
        std::set<HWND> missing;
        for (HWND window{}; (window = FindWindowExW(nullptr, window, L"Shell_SecondaryTrayWnd", nullptr));) {
            DWORD process{};
            GetWindowThreadProcessId(window, &process);
            if (process == GetCurrentProcessId() &&
                FindWindowExW(window, nullptr, L"Windows.UI.Composition.DesktopWindowContentBridge", nullptr))
                missing.insert(window);
        }
        if (missing.empty()) return missing;
        std::lock_guard lock(mutex_);
        bool tracksTaskbar = false;
        for (auto const& [handle, entry] : snapshot_) {
            (void)handle;
            if (entry.taskbarWindow) {
                tracksTaskbar = true;
                missing.erase(entry.taskbarWindow);
            }
        }
        // Explorer's WinUI command bar diagnostics don't expose the taskbar.
        if (!tracksTaskbar) missing.clear();
        return missing;
    }

public:
    HRESULT STDMETHODCALLTYPE OnElementStateChanged(InstanceHandle, VisualElementState, LPCWSTR) noexcept override { return S_OK; }

    HRESULT STDMETHODCALLTYPE SetSite(IUnknown* site) noexcept override {
        try {
            if (!site) return S_OK;
            std::lock_guard lock(lifetime_);
            if (session_.Get()) return HRESULT_FROM_WIN32(ERROR_BUSY);
            stopped_ = false;
            site_.copy_from(site);
            diagnostics_ = site_.as<IXamlDiagnostics>();
            service_ = site_.as<IVisualTreeService>();
            BSTR data{};
            check_hresult(diagnostics_->GetInitializationData(&data));
            std::wstring name(data, SysStringLen(data));
            SysFreeString(data);
            if (!session_.Open(name)) return E_ACCESSDENIED;
            session_.Get()->processId = GetCurrentProcessId();
            InterlockedIncrement(&session_.Get()->attached);
            auto self = get_strong();
            std::thread([self] {
                try {
                    init_apartment(apartment_type::multi_threaded);
                    check_hresult(self->service_->AdviseVisualTreeChange(self.get()));
                    bool subscribed = true;
                    std::set<HWND> missingTaskbars;
                    auto nextCheck = GetTickCount64() + 1000;
                    ULONGLONG retryAt{};
                    while (self->session_.Alive()) {
                        auto now = GetTickCount64();
                        if (now >= nextCheck) {
                            nextCheck = now + 1000;
                            auto missing = self->MissingSecondaryTaskbars();
                            if (missing != missingTaskbars) {
                                missingTaskbars = std::move(missing);
                                retryAt = now + 1000;
                            } else if (subscribed && !missingTaskbars.empty() && now >= retryAt) {
                                // A newly created XAML island can be absent from
                                // the live notifications. Request a fresh enumeration
                                // without replacing the session or its active rules.
                                if (SUCCEEDED(self->service_->UnadviseVisualTreeChange(self.get()))) {
                                    subscribed = false;
                                    std::lock_guard lock(self->mutex_);
                                    self->ignoredHandles_.clear();
                                }
                                retryAt = now + 10000;
                            }
                            if (!subscribed)
                                subscribed = SUCCEEDED(self->service_->AdviseVisualTreeChange(self.get()));
                        }
                        if (self->snapshotDirty_.exchange(false, std::memory_order_acq_rel)) {
                            self->WriteSnapshot();
                        }
                        Sleep(PollMilliseconds);
                    }
                    { std::lock_guard lifetimeLock(self->lifetime_); self->stopped_ = true; }
                    std::vector<std::pair<HWND, UiContext*>> windows;
                    { std::lock_guard lock(self->mutex_);
                        for (auto const& [thread, context] : self->contexts_) {
                            (void)thread;
                            windows.emplace_back(context->window, context.get());
                        }
                    }
                    // A hung shell UI can resume after WinForge has exited. Keep
                    // the contexts alive until their owning threads restore them.
                    while (!windows.empty()) {
                        std::erase_if(windows, [](auto const& target) {
                            auto [window, context] = target;
                            if (reinterpret_cast<UiContext*>(GetWindowLongPtrW(window, GWLP_USERDATA)) != context) return true;
                            DWORD_PTR restored{};
                            return SendMessageTimeoutW(window, WM_APP + 2, 0, 0, SMTO_ABORTIFHUNG, 1000, &restored) != 0;
                        });
                        if (!windows.empty()) Sleep(500);
                    }
                    if (subscribed && FAILED(self->service_->UnadviseVisualTreeChange(self.get()))) self->RecordError();
                    {
                        std::lock_guard lifetimeLock(self->lifetime_);
                        { std::lock_guard stateLock(self->mutex_);
                            self->contexts_.clear(); self->snapshot_.clear(); self->rootWindows_.clear(); self->ignoredHandles_.clear();
                        }
                        self->service_ = nullptr; self->diagnostics_ = nullptr; self->site_ = nullptr;
                        InterlockedExchange(&self->session_.Get()->closed, 1);
                        self->session_.Close();
                    }
                } catch (...) { self->RecordError(); }
            }).detach();
            return S_OK;
        } catch (...) { return to_hresult(); }
    }

    HRESULT STDMETHODCALLTYPE GetSite(REFIID iid, void** result) noexcept override {
        return site_ ? site_->QueryInterface(iid, result) : E_NOINTERFACE;
    }

    HRESULT STDMETHODCALLTYPE OnVisualTreeChange(ParentChildRelation relation, VisualElement element, VisualMutationType mutation) noexcept override {
        try {
            std::lock_guard lifetimeLock(lifetime_);
            if (stopped_) return S_OK;
            if (mutation == VisualMutationType::Remove) {
                std::lock_guard lock(mutex_);
                for (auto const& [thread, context] : contexts_) {
                    (void)thread;
                    PostMessageW(context->window, WM_APP + 1, static_cast<WPARAM>(element.Handle), 0);
                }
                if (snapshot_.erase(element.Handle)) snapshotDirty_.store(true, std::memory_order_release);
                rootWindows_.erase(element.Handle);
                ignoredHandles_.erase(element.Handle);
            } else {
                std::wstring_view typeView = element.Type ? element.Type : L"";
                {
                    std::lock_guard lock(mutex_);
                    if ((relation.Parent != 0 && ignoredHandles_.contains(relation.Parent)) || IsExcludedElementType(typeView)) {
                        ignoredHandles_.insert(element.Handle);
                        return S_OK;
                    }
                }
                com_ptr<::IInspectable> inspectable;
                check_hresult(diagnostics_->GetIInspectableFromHandle(element.Handle, inspectable.put()));
                if (auto source = inspectable.try_as<Hosting::DesktopWindowXamlSource>()) {
                    HWND window{};
                    if (SUCCEEDED(source.as<IDesktopWindowXamlSourceNative>()->get_WindowHandle(&window))) {
                        std::lock_guard lock(mutex_);
                        if (IsExcludedRootWindow(window)) {
                            ignoredHandles_.insert(element.Handle);
                            return S_OK;
                        }
                        rootWindows_[element.Handle] = window;
                    }
                }
                auto framework = inspectable.try_as<FrameworkElement>();
                if (!framework) {
                    if (ExplorerCommandBarState::Supports(element.Type ? element.Type : L"")) {
                        auto& context = Context();
                        Node node;
                        node.handle = element.Handle; node.parent = relation.Parent;
                        node.type = element.Type; node.name = element.Name ? element.Name : L"";
                        node.explorer = std::make_unique<ExplorerCommandBarState>();
                        auto [it, inserted] = context.nodes.try_emplace(node.handle, std::move(node));
                        if (inserted) Apply(context, it->second);
                    }
                    std::lock_guard lock(mutex_);
                    auto& entry = snapshot_[element.Handle];
                    entry.parent = relation.Parent;
                    entry.type = element.Type ? element.Type : L"";
                    entry.name = element.Name ? element.Name : L"";
                    snapshotDirty_.store(true, std::memory_order_release);
                    return S_OK;
                }
                auto self = get_strong();
                std::wstring type = element.Type ? element.Type : L"";
                std::wstring name = element.Name ? element.Name : L"";
                auto track = [self, handle = element.Handle, parent = relation.Parent, type, name] {
                    try { self->Track(handle, parent, type, name); }
                    catch (...) { self->RecordError(); }
                };
                auto dispatcher = framework.Dispatcher();
                if (dispatcher.HasThreadAccess()) track();
                else dispatcher.RunAsync(Windows::UI::Core::CoreDispatcherPriority::Normal, track);
            }
            return S_OK;
        } catch (...) { RecordError(); return S_OK; }
    }

    void Track(InstanceHandle handle, InstanceHandle parent, std::wstring const& type, std::wstring const& name) {
        std::lock_guard lifetimeLock(lifetime_);
        if (stopped_) return;
        {
            std::lock_guard lock(mutex_);
            if (parent != 0 && ignoredHandles_.contains(parent)) {
                ignoredHandles_.insert(handle);
                return;
            }
        }
        auto& context = Context();
        if (context.nodes.size() >= 8192) return;
        com_ptr<::IInspectable> inspectable;
        check_hresult(diagnostics_->GetIInspectableFromHandle(handle, inspectable.put()));
        auto framework = inspectable.try_as<FrameworkElement>();
        if (!framework) return;
        Node node;
        node.handle = handle;
        node.parent = parent;
        node.type = type;
        node.name = name.empty() ? std::wstring(framework.Name()) : name;
        node.element = make_weak(framework);
        auto host = HostWindow(node);
        if (host && IsExcludedRootWindow(host)) {
            std::lock_guard lock(mutex_);
            ignoredHandles_.insert(handle);
            if (snapshot_.erase(handle)) snapshotDirty_.store(true, std::memory_order_release);
            return;
        }
        auto [iterator, inserted] = context.nodes.try_emplace(handle, std::move(node));
        if (inserted) {
            UpdateSnapshot(iterator->second);
            Apply(context, iterator->second);
        }
    }

    void UpdateSnapshot(Node const& node) {
        if (node.explorer) {
            SnapshotNode entry;
            entry.parent = node.parent; entry.type = node.type; entry.name = node.name;
            ExplorerPropertyChain chain(service_.get(), node.handle);
            for (unsigned int i = 0; i < chain.count; ++i) {
                auto const& p = chain.values[i];
                if (p.Overridden || !p.PropertyName || !p.Value) continue;
                if (std::wstring(p.PropertyName) == L"Visibility") entry.visibility = p.Value;
                if (std::wstring(p.PropertyName) == L"ActualHeight") entry.height = wcstod(p.Value, nullptr);
            }
            StoreSnapshot(node.handle, std::move(entry));
            return;
        }
        auto element = node.element.get();
        if (!element) return;
        SnapshotNode entry;
        entry.parent = node.parent;
        entry.type = node.type;
        entry.name = node.name;
        entry.automationId = Automation::AutomationProperties::GetAutomationId(element);
        entry.accessibleName = Automation::AutomationProperties::GetName(element);
        entry.width = element.ActualWidth();
        entry.height = element.ActualHeight();
        auto host = HostWindow(node);
        if (host && node.type == L"Taskbar.TaskbarFrame") entry.taskbarWindow = GetAncestor(host, GA_ROOT);
        RECT hostBounds{};
        if (host && GetWindowRect(host, &hostBounds)) {
            entry.hostHeight = hostBounds.bottom - hostBounds.top;
            try {
                auto relative = element.TransformToVisual(nullptr).TransformBounds(
                    Rect{0, 0, static_cast<float>(entry.width), static_cast<float>(entry.height)});
                auto scale = static_cast<float>(GetDpiForWindow(host)) / 96.0f;
                entry.screenBounds = Rect{hostBounds.left + relative.X * scale, hostBounds.top + relative.Y * scale,
                    relative.Width * scale, relative.Height * scale};
            } catch (...) { }
        }
        entry.dockAnimation = node.dock != nullptr;
        entry.dockScale = node.dock ? node.dock->Scale() : 1.0;
        entry.opacity = element.Opacity();
        entry.visibility = element.Visibility() == Visibility::Visible ? L"Visible" : L"Collapsed";
        if (auto text = element.try_as<TextBlock>()) entry.text = text.Text();
        if (auto shape = element.try_as<Shapes::Shape>()) {
            if (auto brush = shape.Fill().try_as<SolidColorBrush>()) {
                auto color = brush.Color();
                wchar_t value[10]{};
                swprintf_s(value, L"#%02X%02X%02X%02X", color.A, color.R, color.G, color.B);
                entry.fill = value;
            }
        }
        StoreSnapshot(node.handle, std::move(entry));
    }

    void StoreSnapshot(InstanceHandle handle, SnapshotNode entry) {
        std::lock_guard lock(mutex_);
        auto [iterator, inserted] = snapshot_.try_emplace(handle, std::move(entry));
        if (!inserted) {
            if (iterator->second == entry) return;
            iterator->second = std::move(entry);
        }
        snapshotDirty_.store(true, std::memory_order_release);
    }

    HWND HostWindow(Node const& node) {
        if (node.hostWindow && IsWindow(node.hostWindow)) return node.hostWindow;
        std::lock_guard lock(mutex_);
        auto ancestor = node.parent;
        for (unsigned int depth = 0; ancestor && depth < 64; ++depth) {
            if (auto root = rootWindows_.find(ancestor); root != rootWindows_.end()) {
                node.hostWindow = root->second;
                return root->second;
            }
            auto parent = snapshot_.find(ancestor);
            if (parent == snapshot_.end()) break;
            ancestor = parent->second.parent;
        }
        return nullptr;
    }

    void Poll(UiContext& context) noexcept {
        try {
            std::lock_guard lifetimeLock(lifetime_);
            if (stopped_) return;
            if (!session_.Alive()) {
                context.explorerLayouts.clear();
                for (auto& [handle, node] : context.nodes) { (void)handle; Restore(node); }
                context.configuration = nullptr;
                context.revision = -1;
                context.networkSpeed = nullptr;
                context.networkSpeedRevision = 0;
                return;
            }
            std::wstring json;
            LONG revision = context.revision;
            if (session_.Read(json, revision)) {
                auto configuration = JsonObject::Parse(json);
                context.configuration = configuration;
                context.revision = revision;
                for (auto& [handle, node] : context.nodes) { (void)handle; Apply(context, node); }
                InterlockedExchange(&session_.Get()->appliedRevision, revision);
            }
            std::wstring networkSpeed;
            if (session_.ReadNetworkSpeed(networkSpeed, context.networkSpeedRevision))
                context.networkSpeed = networkSpeed.empty() ? nullptr : JsonObject::Parse(networkSpeed);
            bool hideExplorer = false;
            for (auto const& [handle, node] : context.nodes) {
                (void)handle;
                if (node.explorer && node.type.find(L"CommandBarControl") != std::wstring::npos && !node.explorer->saved.empty()) hideExplorer = true;
            }
            if (!hideExplorer) context.explorerLayouts.clear();
            else {
                for (auto it = context.explorerLayouts.begin(); it != context.explorerLayouts.end();) {
                    if (!IsWindow(it->first)) it = context.explorerLayouts.erase(it); else ++it;
                }
                EnumThreadWindows(GetCurrentThreadId(), [](HWND window, LPARAM param) -> BOOL {
                    auto& layouts = reinterpret_cast<UiContext*>(param)->explorerLayouts;
                    if (ExplorerCommandBarLayout::Class(window) == L"CabinetWClass" && !layouts.contains(window))
                        layouts.emplace(window, std::make_unique<ExplorerCommandBarLayout>(window));
                    return TRUE;
                }, reinterpret_cast<LPARAM>(&context));
                for (auto& [window, layout] : context.explorerLayouts) { (void)window; layout->Update(); }
            }
            for (auto& [handle, node] : context.nodes) {
                (void)handle;
                if (node.name == L"SystemTrayFrameGrid") {
                    if (!context.networkSpeed) node.networkSpeed.reset();
                    else if (auto host = node.element.get().try_as<StackPanel>()) {
                        if (!node.networkSpeed) node.networkSpeed = std::make_unique<TaskbarNetworkSpeed>(host);
                        node.networkSpeed->Update(context.networkSpeed, context.networkSpeedRevision);
                    }
                }
                if (node.geometry && !node.geometry->Refresh())
                    RecordError(HRESULT_FROM_WIN32(GetLastError()), node.geometry->DescribeDiagnostic());
                // Explorer refreshes the fixed icon column and panel width
                // when button states change. Preserve the active compact size.
                if (node.iconColumn) {
                    auto width = GridLength{node.iconColumnWidth, GridUnitType::Pixel};
                    auto current = node.iconColumn.Width();
                    if (current.Value != width.Value || current.GridUnitType != width.GridUnitType)
                        node.iconColumn.Width(width);
                    if (auto element = node.element.get()) {
                        for (auto const& saved : node.saved) {
                            if (saved.name == L"Width" && element.Width() != std::stod(saved.desired))
                                element.Width(std::stod(saved.desired));
                        }
                    }
                }
            }
            RefreshSnapshots(context);
        } catch (...) { RecordError(); }
    }

    void RefreshSnapshots(UiContext& context) {
        // Geometry and accessibility queries run on the shell's own input thread.
        // Spread a large tree across timer ticks, resuming after the last sampled handle.
        auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(4);
        auto current = context.lastSampled == 0 ? context.nodes.begin() : context.nodes.upper_bound(context.lastSampled);
        while (current != context.nodes.end()) {
            context.lastSampled = current->first;
            UpdateSnapshot(current->second);
            ++current;
            if (std::chrono::steady_clock::now() >= deadline) break;
        }
        if (current == context.nodes.end()) context.lastSampled = 0;
    }
};

struct Factory : implements<Factory, IClassFactory> {
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** result) noexcept override {
        if (outer) return CLASS_E_NOAGGREGATION;
        try { return make_self<Tap>()->QueryInterface(iid, result); }
        catch (...) { return to_hresult(); }
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL) noexcept override { return S_OK; }
};
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID iid, void** result) {
    if (clsid != winforge::shell::TapClassId) return CLASS_E_CLASSNOTAVAILABLE;
    try { return winrt::make_self<winforge::shell::Factory>()->QueryInterface(iid, result); }
    catch (...) { return winrt::to_hresult(); }
}
STDAPI DllCanUnloadNow() { return S_FALSE; }

