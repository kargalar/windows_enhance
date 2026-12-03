#pragma once

namespace winforge::shell {
class TaskbarNetworkSpeed {
    struct Direction {
        StackPanel row;
        TextBlock arrow;
        TextBlock value;
        TextBlock unit;
        hstring text;

        explicit Direction(wchar_t const* symbol) {
            row.Orientation(Orientation::Horizontal);
            row.VerticalAlignment(VerticalAlignment::Center);
            row.Visibility(Visibility::Collapsed);
            arrow.Text(symbol);
            value.TextAlignment(TextAlignment::Right);
            value.FontWeight(Windows::UI::Text::FontWeights::SemiBold());
            unit.Margin(Thickness{4, 0, 0, 0});
            for (auto const& label : {arrow, value, unit}) {
                label.VerticalAlignment(VerticalAlignment::Center);
                label.FontFamily(Media::FontFamily(L"Segoe UI"));
                row.Children().Append(label);
            }
        }

        void SetFont(double size) {
            arrow.FontSize(size);
            arrow.Width(std::max(12.0, size));
            value.FontSize(size);
            value.Width(std::ceil(size * 3.6));
            auto unitSize = std::max(8.0, size * .84);
            unit.FontSize(unitSize);
            unit.Width(std::ceil(unitSize * 2.95));
            row.Height(std::max(16.0, size + 5));
        }

        void SetText(hstring const& next) {
            if (text == next) return;
            if (text.empty() != next.empty())
                row.Visibility(next.empty() ? Visibility::Collapsed : Visibility::Visible);
            text = next;
            auto display = std::wstring_view(next);
            auto separator = display.find(L' ');
            value.Text(hstring(display.substr(0, separator)));
            unit.Text(separator == std::wstring_view::npos ? hstring{} : hstring(display.substr(separator + 1)));
        }
    };

    struct Layout {
        double font{};
        double gap{};
        bool stacked{};
        bool bothDirections{};

        bool operator==(Layout const&) const = default;
    };

    StackPanel host_;
    Viewbox view_;
    Border card_;
    StackPanel rates_;
    Border divider_;
    Direction download_{L"\u2193"};
    Direction upload_{L"\u2191"};
    LONG revision_{-1};
    int palette_{-1};
    double hostHeight_{};
    Layout layout_{};

    void ApplyLayout(Layout const& layout) {
        if (layout_ == layout) return;
        auto [font, gap, stacked, bothDirections] = layout;
        view_.Margin(Thickness{0, 0, gap, 0});
        card_.Padding(stacked ? Thickness{8, 2, 8, 2} : Thickness{8, 4, 8, 4});
        rates_.Orientation(stacked ? Orientation::Vertical : Orientation::Horizontal);
        divider_.Visibility(bothDirections ? Visibility::Visible : Visibility::Collapsed);
        divider_.Width(stacked ? std::numeric_limits<double>::quiet_NaN() : 1);
        divider_.Height(stacked ? 1 : std::max(12.0, font));
        divider_.VerticalAlignment(VerticalAlignment::Center);
        divider_.Margin(stacked ? Thickness{1, 0, 1, 0} : Thickness{6, 0, 6, 0});
        if (layout_.font != font) {
            download_.SetFont(font);
            upload_.SetFont(font);
        }
        layout_ = layout;
    }

    static SolidColorBrush ColorBrush(uint32_t rgb, uint8_t opacity = 255) {
        return SolidColorBrush(Windows::UI::Color{opacity, static_cast<uint8_t>(rgb >> 16),
            static_cast<uint8_t>(rgb >> 8), static_cast<uint8_t>(rgb)});
    }

    static SolidColorBrush SystemBrush(int index) {
        auto rgb = GetSysColor(index);
        return SolidColorBrush(Windows::UI::Color{255, GetRValue(rgb), GetGValue(rgb), GetBValue(rgb)});
    }

    void RefreshTheme() {
        HIGHCONTRASTW contrast{sizeof(HIGHCONTRASTW), 0, nullptr};
        auto highContrast = SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(contrast), &contrast, 0) &&
            (contrast.dwFlags & HCF_HIGHCONTRASTON) != 0;
        auto palette = highContrast ? 2 : host_.ActualTheme() == ElementTheme::Light ? 1 : 0;
        if (palette_ == palette) return;
        palette_ = palette;
        auto light = palette == 1;
        auto text = highContrast ? SystemBrush(COLOR_WINDOWTEXT) : ColorBrush(light ? 0x172334 : 0xF3F6FC);
        auto secondary = highContrast ? text : ColorBrush(light ? 0x475569 : 0xBEC9D8);
        auto line = highContrast ? text : ColorBrush(light ? 0x475569 : 0xBEC9D8, 72);
        card_.Background(highContrast ? SystemBrush(COLOR_WINDOW) : ColorBrush(light ? 0xF4F6F8 : 0x20252E, 245));
        card_.BorderBrush(line);
        divider_.Background(line);
        download_.arrow.Foreground(highContrast ? text : ColorBrush(light ? 0x00628F : 0x78D6FF));
        upload_.arrow.Foreground(highContrast ? text : ColorBrush(light ? 0x6540A1 : 0xD3B9FF));
        for (auto direction : {&download_, &upload_}) {
            direction->value.Foreground(text);
            direction->unit.Foreground(secondary);
        }
    }

public:
    explicit TaskbarNetworkSpeed(StackPanel const& host) : host_(host) {
        view_.Name(L"WinForgeNetworkSpeed");
        view_.IsHitTestVisible(false);
        view_.VerticalAlignment(VerticalAlignment::Center);
        view_.Stretch(Stretch::Uniform);
        view_.StretchDirection(StretchDirection::DownOnly);
        card_.CornerRadius(CornerRadius{8, 8, 8, 8});
        card_.BorderThickness(Thickness{1, 1, 1, 1});
        rates_.Children().Append(download_.row);
        rates_.Children().Append(divider_);
        rates_.Children().Append(upload_.row);
        card_.Child(rates_);
        view_.Child(card_);
        host_.Children().InsertAt(0, view_);
    }

    ~TaskbarNetworkSpeed() {
        try {
            uint32_t index{};
            if (host_.Children().IndexOf(view_, index)) host_.Children().RemoveAt(index);
        } catch (...) { }
    }

    void Update(JsonObject const& state, LONG revision) {
        auto height = host_.ActualHeight();
        if (height > 0 && height != hostHeight_) {
            view_.MaxHeight(height);
            hostHeight_ = height;
        }
        RefreshTheme();
        if (revision_ == revision) return;
        auto readText = [&](wchar_t const* key) {
            auto property = state.GetNamedValue(key);
            return property.ValueType() == JsonValueType::String ? property.GetString() : hstring{};
        };
        auto download = readText(L"download");
        auto upload = readText(L"upload");
        auto bothDirections = !download.empty() && !upload.empty();
        auto stacked = state.GetNamedBoolean(L"stacked") && bothDirections;
        auto font = std::clamp(state.GetNamedNumber(L"fontSize"), 8.0, 18.0);
        auto gap = std::clamp(state.GetNamedNumber(L"gap"), 0.0, 200.0);
        ApplyLayout({font, gap, stacked, bothDirections});
        download_.SetText(download);
        upload_.SetText(upload);
        revision_ = revision;
    }
};
}
