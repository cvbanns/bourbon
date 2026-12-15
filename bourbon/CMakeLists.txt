cmake_minimum_required(VERSION 3.16)
project(bourbon_lookup LANGUAGES CXX)

function(bourbon_test name)
    add_executable(${name} ${name}.cpp)
    target_compile_features(${name} PRIVATE cxx_std_17)
    if(MSVC)
        target_compile_options(${name} PRIVATE /W4 /WX)
    else()
        target_compile_options(${name} PRIVATE -Wall -Wextra -Wpedantic -Werror)
    endif()
endfunction()

bourbon_test(lookup_test)
bourbon_test(storage_test)

enable_testing()
add_test(NAME lookup_correctness COMMAND lookup_test)
add_test(NAME storage_correctness COMMAND storage_test)
# Optional cross-check against C#-written files:
#   dotnet run --project ../bourbon-csharp -c Release -- --write-fixture <dir>
#   storage_test <dir>
