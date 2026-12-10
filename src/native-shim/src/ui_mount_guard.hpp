#pragma once

#include <cstddef>
#include <string>
#include <utility>
#include <vector>

namespace nativemods {

// The top-level ids of a .ui as the host read them, '\n'-separated (ui_create_window_with_ids). An empty id anywhere
// means the ids are unknown: false, and the mount is not checked (as before).
inline bool ui_split_root_ids(const std::wstring& joined, std::vector<std::wstring>& out) {
    out.clear();
    size_t start = 0;
    for (;;) {
        const size_t nl = joined.find(L'\n', start);
        std::wstring id = joined.substr(start, nl == std::wstring::npos ? std::wstring::npos : nl - start);
        if (id.empty()) {
            out.clear();
            return false;
        }
        out.push_back(std::move(id));
        if (nl == std::wstring::npos) return true;
        start = nl + 1;
    }
}

}  // namespace nativemods
