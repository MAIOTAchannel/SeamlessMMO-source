# Exercise the exact C# pack producer owned by module 02 in a private build directory.
file(MAKE_DIRECTORY "${WORK}")
file(COPY "${PROJECT}" DESTINATION "${WORK}")
execute_process(COMMAND dotnet run --project "${WORK}/world_pack_reference.csproj" -- "${WORK}/pack"
                WORKING_DIRECTORY "${WORK}" COMMAND_ERROR_IS_FATAL ANY)
execute_process(COMMAND "${INSPECT}" "${WORK}/pack" --list --point 1 10 3
                OUTPUT_VARIABLE output COMMAND_ERROR_IS_FATAL ANY)
foreach(expected IN ITEMS "registered=0" "skipped shape prefab template" "down 1,10,3 miss")
    string(FIND "${output}" "${expected}" index)
    if(index LESS 0)
        message(FATAL_ERROR "Missing '${expected}' in ${output}")
    endif()
endforeach()
