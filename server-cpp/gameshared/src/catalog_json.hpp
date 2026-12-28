#pragma once

#include <seamless/gameshared/catalogs.hpp>
#include <boost/json.hpp>

namespace seamless::gameshared::catalog_json {
enum class Schema { item, quest, skill, reward, progress_item };

struct Document {
    boost::json::value value;
    CatalogDiagnostic diagnostic;
};

Document parse(std::string_view input, Schema schema);

inline CatalogDiagnostic invalid_definition(std::string message, std::string exception = {}) {
    return {CatalogError::invalid_definition, std::move(exception), std::move(message)};
}
inline CatalogDiagnostic null_reference() {
    return invalid_definition("Object reference not set to an instance of an object.", "NullReferenceException");
}
inline CatalogDiagnostic progress_invalid() {
    return invalid_definition("The canonical item catalog has missing metadata or unsupported values.", "InvalidOperationException");
}
inline CatalogDiagnostic progress_object_required(std::string_view actual) {
    return invalid_definition("The requested operation requires an element of type 'Object', but the target element has type '" +
        std::string(actual) + "'.", "InvalidOperationException");
}
}
