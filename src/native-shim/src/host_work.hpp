#pragma once

namespace nativemods {

// Count before testing admission. Shutdown closes admission and fails fast
// while a callback can still hold host state or invoke another resolver.
class ActiveWork {
public:
    ActiveWork() noexcept;
    ~ActiveWork();
    ActiveWork(const ActiveWork&) = delete;
    ActiveWork& operator=(const ActiveWork&) = delete;

    bool admitted() const noexcept { return admitted_; }

private:
    // A rejected callback may resume after the next host has started.
    bool admitted_;
};

} // namespace nativemods
