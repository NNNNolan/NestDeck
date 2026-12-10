cmake_minimum_required(VERSION 3.24)

project(RemoteFreeRdpBridge VERSION 0.1.0 LANGUAGES C)

if(NOT WIN32)
    message(FATAL_ERROR "Remote.FreeRdp.Bridge ABI v1 preflight is Windows-only in this step")
endif()
if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "Remote.FreeRdp.Bridge ABI v1 preflight requires a 64-bit Windows toolchain")
endif()

message(STATUS "R09 FreeRDP bridge target: Windows x64")

include(CTest)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_C_EXTENSIONS OFF)

set(REMOTE_RDP_OPENSSL_RUNTIME_DIR "" CACHE PATH
    "Directory containing the OpenSSL runtime DLLs used by FreeRDP")
set(REMOTE_RDP_WINDOWS_RUNTIME_DIR "" CACHE PATH
    "Optional directory containing the MSVC runtime DLLs for the preflight smoke test")

find_package(FreeRDP 3.34.1 EXACT CONFIG REQUIRED)
find_package(FreeRDP-Client 3.34.1 EXACT CONFIG REQUIRED)
find_package(WinPR 3.34.1 EXACT CONFIG REQUIRED)

add_library(remote_rdp_bridge SHARED
    src/clipboard.c
    src/remote_rdp_bridge.c
)

target_include_directories(remote_rdp_bridge
    PUBLIC
        "${CMAKE_CURRENT_SOURCE_DIR}/include"
)

target_compile_definitions(remote_rdp_bridge PRIVATE REMOTE_RDP_BRIDGE_EXPORTS)
target_link_libraries(remote_rdp_bridge PRIVATE freerdp freerdp-client winpr)

set_target_properties(remote_rdp_bridge PROPERTIES
    OUTPUT_NAME "Remote.FreeRdp.Bridge"
    PREFIX ""
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/lib"
)

if(MSVC)
    target_compile_options(remote_rdp_bridge PRIVATE /W4 /WX)
endif()

if(WIN32)
    set(REMOTE_RDP_TEST_DLLS
        "$<TARGET_FILE:freerdp>"
        "$<TARGET_FILE:freerdp-client>"
        "$<TARGET_FILE:winpr>"
    )

    if(REMOTE_RDP_OPENSSL_RUNTIME_DIR)
        file(GLOB REMOTE_RDP_OPENSSL_DLLS
            "${REMOTE_RDP_OPENSSL_RUNTIME_DIR}/*.dll")
        list(APPEND REMOTE_RDP_TEST_DLLS ${REMOTE_RDP_OPENSSL_DLLS})
    endif()

    if(REMOTE_RDP_WINDOWS_RUNTIME_DIR)
        file(GLOB REMOTE_RDP_WINDOWS_DLLS
            "${REMOTE_RDP_WINDOWS_RUNTIME_DIR}/msvcp*.dll"
            "${REMOTE_RDP_WINDOWS_RUNTIME_DIR}/vcruntime*.dll"
            "${REMOTE_RDP_WINDOWS_RUNTIME_DIR}/concrt*.dll")
        list(APPEND REMOTE_RDP_TEST_DLLS ${REMOTE_RDP_WINDOWS_DLLS})
    endif()

    add_custom_command(TARGET remote_rdp_bridge POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_if_different
            ${REMOTE_RDP_TEST_DLLS}
            "$<TARGET_FILE_DIR:remote_rdp_bridge>"
        VERBATIM
    )
endif()

if(WIN32 AND BUILD_TESTING)
    add_executable(remote_rdp_preflight tests/preflight_smoke.c)
    target_include_directories(remote_rdp_preflight PRIVATE
        "${CMAKE_CURRENT_SOURCE_DIR}/include"
        "${FreeRDP_INCLUDE_DIR}"
        "${WinPR_INCLUDE_DIR}"
    )
    if(MSVC)
        target_compile_options(remote_rdp_preflight PRIVATE /W4)
    endif()
    set_target_properties(remote_rdp_preflight PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    )

    add_test(
        NAME remote_rdp_abi_preflight
        COMMAND remote_rdp_preflight "$<TARGET_FILE:remote_rdp_bridge>"
    )
    set_tests_properties(remote_rdp_abi_preflight PROPERTIES
        WORKING_DIRECTORY "$<TARGET_FILE_DIR:remote_rdp_bridge>"
    )

    add_executable(remote_rdp_session_contract tests/session_contract_smoke.c)
    target_link_libraries(remote_rdp_session_contract PRIVATE remote_rdp_bridge)
    if(MSVC)
        target_compile_options(remote_rdp_session_contract PRIVATE /W4)
    endif()
    set_target_properties(remote_rdp_session_contract PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    )

    add_test(
        NAME remote_rdp_session_contract
        COMMAND remote_rdp_session_contract
    )
    set_tests_properties(remote_rdp_session_contract PROPERTIES
        WORKING_DIRECTORY "$<TARGET_FILE_DIR:remote_rdp_bridge>"
    )

    add_executable(
        remote_rdp_start_winsock_regression
        tests/start_winsock_regression.c
    )
    target_link_libraries(remote_rdp_start_winsock_regression PRIVATE
        remote_rdp_bridge
    )
    if(MSVC)
        target_compile_options(remote_rdp_start_winsock_regression PRIVATE /W4 /WX)
    endif()
    set_target_properties(remote_rdp_start_winsock_regression PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    )

    add_test(
        NAME remote_rdp_start_winsock_regression
        COMMAND remote_rdp_start_winsock_regression
    )
    set_tests_properties(remote_rdp_start_winsock_regression PROPERTIES
        WORKING_DIRECTORY "$<TARGET_FILE_DIR:remote_rdp_bridge>"
    )

    add_executable(remote_rdp_settings_contract
        src/clipboard.c
        tests/settings_contract_smoke.c
    )
    target_include_directories(remote_rdp_settings_contract PRIVATE
        "${CMAKE_CURRENT_SOURCE_DIR}/include"
    )
    target_link_libraries(remote_rdp_settings_contract PRIVATE freerdp freerdp-client winpr)
    add_dependencies(remote_rdp_settings_contract remote_rdp_bridge)
    if(MSVC)
        target_compile_options(remote_rdp_settings_contract PRIVATE /W4)
    endif()
    set_target_properties(remote_rdp_settings_contract PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    )

    add_test(
        NAME remote_rdp_settings_contract
        COMMAND remote_rdp_settings_contract
    )
    set_tests_properties(remote_rdp_settings_contract PROPERTIES
        WORKING_DIRECTORY "$<TARGET_FILE_DIR:remote_rdp_bridge>"
    )

    add_executable(remote_rdp_security_contract
        src/clipboard.c
        tests/security_contract_smoke.c
    )
    target_include_directories(remote_rdp_security_contract PRIVATE
        "${CMAKE_CURRENT_SOURCE_DIR}/include"
        "${FreeRDP_INCLUDE_DIR}"
        "${WinPR_INCLUDE_DIR}"
    )
    target_link_libraries(remote_rdp_security_contract PRIVATE freerdp freerdp-client winpr)
    add_dependencies(remote_rdp_security_contract remote_rdp_bridge)
    if(MSVC)
        target_compile_options(remote_rdp_security_contract PRIVATE /W4)
    endif()
    set_target_properties(remote_rdp_security_contract PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    )

    add_test(
        NAME remote_rdp_security_contract
        COMMAND remote_rdp_security_contract
    )
    set_tests_properties(remote_rdp_security_contract PROPERTIES
        WORKING_DIRECTORY "$<TARGET_FILE_DIR:remote_rdp_bridge>"
    )

    add_executable(remote_rdp_lifecycle_contract
        src/clipboard.c
        tests/lifecycle_contract_smoke.c
    )
    target_include_directories(remote_rdp_lifecycle_contract PRIVATE
        "${CMAKE_CURRENT_SOURCE_DIR}/include"
        "${FreeRDP_INCLUDE_DIR}"
        "${WinPR_INCLUDE_DIR}"
    )
    target_compile_definitions(remote_rdp_lifecycle_contract PRIVATE
        REMOTE_RDP_BRIDGE_TESTING
    )
    target_link_libraries(remote_rdp_lifecycle_contract PRIVATE freerdp freerdp-client winpr)
    add_dependencies(remote_rdp_lifecycle_contract remote_rdp_bridge)
    if(MSVC)
        target_compile_options(remote_rdp_lifecycle_contract PRIVATE /W4)
    endif()
    set_target_properties(remote_rdp_lifecycle_contract PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    )

    add_test(
        NAME remote_rdp_lifecycle_contract
        COMMAND remote_rdp_lifecycle_contract
    )
    set_tests_properties(remote_rdp_lifecycle_contract PROPERTIES
        WORKING_DIRECTORY "$<TARGET_FILE_DIR:remote_rdp_bridge>"
    )

    add_executable(remote_rdp_clipboard_contract tests/clipboard_contract_smoke.c)
    target_link_libraries(remote_rdp_clipboard_contract PRIVATE remote_rdp_bridge)
    if(MSVC)
        target_compile_options(remote_rdp_clipboard_contract PRIVATE /W4)
    endif()
    set_target_properties(remote_rdp_clipboard_contract PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    )

    add_test(
        NAME remote_rdp_clipboard_contract
        COMMAND remote_rdp_clipboard_contract
    )
    set_tests_properties(remote_rdp_clipboard_contract PROPERTIES
        WORKING_DIRECTORY "$<TARGET_FILE_DIR:remote_rdp_bridge>"
    )

    add_executable(
        remote_rdp_clipboard_state_contract
        tests/clipboard_state_contract_smoke.c
    )
    target_include_directories(remote_rdp_clipboard_state_contract PRIVATE
        "${CMAKE_CURRENT_SOURCE_DIR}/include"
        "${FreeRDP_INCLUDE_DIR}"
        "${WinPR_INCLUDE_DIR}"
    )
    target_link_libraries(remote_rdp_clipboard_state_contract PRIVATE
        freerdp freerdp-client winpr
    )
    add_dependencies(remote_rdp_clipboard_state_contract remote_rdp_bridge)
    if(MSVC)
        target_compile_options(remote_rdp_clipboard_state_contract PRIVATE /W4)
    endif()
    set_target_properties(remote_rdp_clipboard_state_contract PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    )

    add_test(
        NAME remote_rdp_clipboard_state_contract
        COMMAND remote_rdp_clipboard_state_contract
    )
    set_tests_properties(remote_rdp_clipboard_state_contract PROPERTIES
        WORKING_DIRECTORY "$<TARGET_FILE_DIR:remote_rdp_bridge>"
    )
endif()

install(TARGETS remote_rdp_bridge
    RUNTIME DESTINATION bin
    LIBRARY DESTINATION lib
    ARCHIVE DESTINATION lib
)
install(FILES include/remote_rdp_bridge.h DESTINATION include)
