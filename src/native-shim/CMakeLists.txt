cmake_minimum_required(VERSION 3.20)
project(LocalExileClientHostShim LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

# ==============================================================================
# Build Commands Reference
# ==============================================================================
# 1. Linux host-side library + C++20 unit test build:
#      cmake -S src/native-shim -B build/native-shim -DCMAKE_BUILD_TYPE=Release
#      cmake --build build/native-shim
#      ctest --test-dir build/native-shim --output-on-failure
#
# 2. Windows x64 native MSVC build (produces LocalExile.ClientHost.dll + version.dll):
#      cmake -S src/native-shim -B build/native-shim-win64 -G "Visual Studio 17 2022" -A x64
#      cmake --build build/native-shim-win64 --config Release
#
# 3. Linux -> Windows x64 MinGW-w64 cross-compile:
#      cmake -S src/native-shim -B build/native-shim-win64 \
#        -DCMAKE_TOOLCHAIN_FILE=src/native-shim/cmake/mingw-w64-x86_64.cmake \
#        -DCMAKE_BUILD_TYPE=Release
#      cmake --build build/native-shim-win64
# ==============================================================================

find_package(Python3 COMPONENTS Interpreter REQUIRED)
set(ADDRESS_CODEGEN_SCRIPT "${CMAKE_CURRENT_SOURCE_DIR}/../../scripts/generate-address-table.py")
set(ADDRESS_JSON_3D "${CMAKE_CURRENT_SOURCE_DIR}/../../data/addresses/3.29.3d.json")
set(ADDRESS_JSON_3C "${CMAKE_CURRENT_SOURCE_DIR}/../../data/addresses/3.29.3c.json")
set(ADDRESS_JSON_3C_328126 "${CMAKE_CURRENT_SOURCE_DIR}/../../data/addresses/3.29.3c-328126.json")
set(ADDRESS_SCHEMA "${CMAKE_CURRENT_SOURCE_DIR}/../../data/addresses/address-library.schema.json")
set(ADDRESS_STAMP "${CMAKE_CURRENT_BINARY_DIR}/address_table_generated.stamp")

add_custom_command(
    OUTPUT "${ADDRESS_STAMP}"
    COMMAND ${Python3_EXECUTABLE} "${ADDRESS_CODEGEN_SCRIPT}"
    COMMAND ${Python3_EXECUTABLE} "${ADDRESS_CODEGEN_SCRIPT}" --check
    COMMAND ${CMAKE_COMMAND} -E touch "${ADDRESS_STAMP}"
    DEPENDS
        "${ADDRESS_CODEGEN_SCRIPT}"
        "${ADDRESS_JSON_3D}"
        "${ADDRESS_JSON_3C}"
        "${ADDRESS_JSON_3C_328126}"
        "${ADDRESS_SCHEMA}"
        "${CMAKE_CURRENT_SOURCE_DIR}/src/address_table.cpp"
    COMMENT "Generating and verifying address_table.cpp from data/addresses/*.json"
    VERBATIM
)
add_custom_target(generate_address_table DEPENDS "${ADDRESS_STAMP}")

# Vendored MIT third-party Dear ImGui 1.92.9b + ImPlot (compiled with warnings disabled so LECE keeps /WX / -Werror).
set(IMGUI_SOURCES
    third_party/imgui/imgui.cpp
    third_party/imgui/imgui_draw.cpp
    third_party/imgui/imgui_tables.cpp
    third_party/imgui/imgui_widgets.cpp
    third_party/implot/implot.cpp
    third_party/implot/implot_items.cpp
)
if(WIN32)
    list(APPEND IMGUI_SOURCES
        third_party/imgui/backends/imgui_impl_dx12.cpp
        third_party/imgui/backends/imgui_impl_vulkan.cpp
    )
endif()

add_library(lece_imgui STATIC ${IMGUI_SOURCES})
set_target_properties(lece_imgui PROPERTIES POSITION_INDEPENDENT_CODE ON)
target_include_directories(lece_imgui PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/third_party/imgui
    ${CMAKE_CURRENT_SOURCE_DIR}/third_party/implot
    ${CMAKE_CURRENT_SOURCE_DIR}/third_party/vulkan
)
if(WIN32)
    target_compile_definitions(lece_imgui PUBLIC IMGUI_IMPL_VULKAN_NO_PROTOTYPES VK_NO_PROTOTYPES)
    target_link_libraries(lece_imgui PUBLIC dxgi d3dcompiler)
endif()
if(MSVC)
    target_compile_options(lece_imgui PRIVATE /W0 /EHa)
else()
    target_compile_options(lece_imgui PRIVATE -w)
endif()

# Share the offline 3.29 factory and animation catalogs with the managed simulator.
set(action_catalog "${CMAKE_CURRENT_BINARY_DIR}/action_catalog.hpp")
set(catalog_source "")
foreach(name IN ITEMS action-factories action-reserved animation-ids)
    set(path "${CMAKE_CURRENT_SOURCE_DIR}/../../data/addresses/${name}-3.29.txt")
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${path}")
    file(STRINGS "${path}" ids)
    string(REPLACE "-" "_" variable "${name}")
    string(REPLACE ";" "\",\"" ids "${ids}")
    string(APPEND catalog_source "constexpr const char* ${variable}[] = {\"${ids}\"};\n")
endforeach()
file(GENERATE OUTPUT "${action_catalog}" CONTENT "${catalog_source}")
set_source_files_properties(src/action_services.cpp PROPERTIES INCLUDE_DIRECTORIES "${CMAKE_CURRENT_BINARY_DIR}")

set(SHIM_SOURCES
    src/address_table.cpp
    src/hook_engine.cpp
    src/exception_wall.cpp
    src/game_allocator.cpp
    src/frame_queue.cpp
    src/overlay_and_channels.cpp
    src/overlay_runtime.cpp
    src/overlay_dx12.cpp
    src/overlay_vulkan.cpp
    src/virtual_focus.cpp
    src/xinput_throttle.cpp
    src/fast_label_layout.cpp
    src/allflame_tooltip_patch.cpp
    src/live_audio.cpp
    src/live_engine_hooks.cpp
    src/phase1_services.cpp
    src/phase2_services.cpp
    src/phase4_services.cpp
    src/phase5_services.cpp
    src/phase6_services.cpp
    src/action_services.cpp
    src/passive_tree_patch.cpp
    src/passive_tree_class_patch.cpp
    src/atlas_cluster_jewels.cpp
    src/atlas_widgets_patch.cpp
    src/coreclr_bootstrap.cpp
    src/extreme_trace.cpp
    src/shim_logger.cpp
    src/client_host_shim.cpp
)

if(WIN32)
    list(APPEND SHIM_SOURCES src/LocalExile.ClientHost.def)
endif()

add_library(LocalExile.ClientHost SHARED ${SHIM_SOURCES})
add_dependencies(LocalExile.ClientHost generate_address_table)
target_link_libraries(LocalExile.ClientHost PRIVATE lece_imgui)
target_include_directories(LocalExile.ClientHost
    PUBLIC
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
    PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/src
)
target_compile_definitions(LocalExile.ClientHost PRIVATE NATIVEMODS_SHIM_EXPORTS NOMINMAX)

if(WIN32)
    set_target_properties(LocalExile.ClientHost PROPERTIES
        PREFIX ""
        OUTPUT_NAME "LocalExile.ClientHost"
        SUFFIX ".dll"
    )
    add_library(version_proxy SHARED src/version_proxy.cpp src/version_proxy.def)
    set_target_properties(version_proxy PROPERTIES
        PREFIX ""
        OUTPUT_NAME "version"
        SUFFIX ".dll"
    )
    if(MINGW)
        # Statically link libgcc, libstdc++, and winpthread so BOTH DLLs depend ONLY
        # on standard Windows system DLLs (kernel32.dll / UCRT / msvcrt.dll).
        set(MINGW_STATIC_LINK_FLAGS
            -static
            -static-libgcc
            -static-libstdc++
            -Wl,--enable-stdcall-fixup
        )
        target_link_options(LocalExile.ClientHost PRIVATE ${MINGW_STATIC_LINK_FLAGS})
        target_link_options(version_proxy PRIVATE ${MINGW_STATIC_LINK_FLAGS})
        target_compile_options(version_proxy PRIVATE -Wall -Wextra -Wpedantic -Werror)
    elseif(MSVC)
        target_compile_options(version_proxy PRIVATE /W4 /WX)
    endif()
endif()

if(MSVC)
    target_compile_options(LocalExile.ClientHost PRIVATE /W4 /WX /EHa)
else()
    target_compile_options(LocalExile.ClientHost PRIVATE -Wall -Wextra -Wpedantic -Werror)
endif()

include(CTest)
if(BUILD_TESTING)
    if(WIN32)
        # On Win32, LocalExile.ClientHost.dll exports strictly the C ABI (.def), so white-box
        # unit tests calling internal nativemods:: helpers link the core sources statically.
        set(SHIM_CORE_SOURCES
            src/address_table.cpp
            src/hook_engine.cpp
            src/exception_wall.cpp
            src/game_allocator.cpp
            src/frame_queue.cpp
            src/overlay_and_channels.cpp
            src/overlay_runtime.cpp
            src/overlay_dx12.cpp
            src/overlay_vulkan.cpp
            src/virtual_focus.cpp
            src/xinput_throttle.cpp
            src/fast_label_layout.cpp
            src/allflame_tooltip_patch.cpp
            src/live_audio.cpp
            src/live_engine_hooks.cpp
            src/phase1_services.cpp
            src/phase2_services.cpp
            src/phase4_services.cpp
            src/phase5_services.cpp
            src/phase6_services.cpp
            src/action_services.cpp
            src/passive_tree_patch.cpp
            src/passive_tree_class_patch.cpp
            src/atlas_cluster_jewels.cpp
            src/atlas_widgets_patch.cpp
            src/coreclr_bootstrap.cpp
            src/extreme_trace.cpp
            src/shim_logger.cpp
            src/client_host_shim.cpp
        )
        add_executable(nativemods_shim_tests tests/shim_tests.cpp ${SHIM_CORE_SOURCES})
        add_dependencies(nativemods_shim_tests generate_address_table)
        target_compile_definitions(nativemods_shim_tests PRIVATE NATIVEMODS_SHIM_STATIC NOMINMAX)
        target_link_libraries(nativemods_shim_tests PRIVATE lece_imgui)
    else()
        add_executable(nativemods_shim_tests tests/shim_tests.cpp)
        add_dependencies(nativemods_shim_tests generate_address_table)
        target_link_libraries(nativemods_shim_tests PRIVATE LocalExile.ClientHost)
    endif()
    target_include_directories(nativemods_shim_tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/src
    )
    if(MSVC)
        # /EHa like LocalExile.ClientHost: the exception wall must be tested under the model it ships with.
        target_compile_options(nativemods_shim_tests PRIVATE /W4 /WX /wd4324 /EHa)
    else()
        target_compile_options(nativemods_shim_tests PRIVATE -Wall -Wextra -Wpedantic -Werror)
    endif()
    if(MINGW)
        target_link_options(nativemods_shim_tests PRIVATE
            -static
            -static-libgcc
            -static-libstdc++
        )
    endif()
    add_test(NAME nativemods_shim_tests COMMAND nativemods_shim_tests)

    if(WIN32)
        add_executable(r1_wine_smoke tests/r1_wine_smoke.cpp)
        target_include_directories(r1_wine_smoke PRIVATE
            ${CMAKE_CURRENT_SOURCE_DIR}/include
        )
        if(MSVC)
            target_compile_options(r1_wine_smoke PRIVATE /W4 /WX)
        else()
            target_compile_options(r1_wine_smoke PRIVATE -Wall -Wextra -Wpedantic -Werror)
        endif()
        if(MINGW)
            target_link_options(r1_wine_smoke PRIVATE
                -static
                -static-libgcc
                -static-libstdc++
            )
        endif()
    endif()
endif()
