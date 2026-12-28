/**
 * @file dotnet_text.hpp
 * @brief .NET の文字列操作（序数比較・Trim・UTF-16 長）と互換のテキストユーティリティ。
 *
 * UTF-8 の std::string/std::string_view を、.NET 文字列（UTF-16）の意味論で扱う。
 */
#pragma once

#include <cstddef>
#include <string>
#include <string_view>

namespace seamless::gameshared {

// Text arguments accept UTF-8 with three-byte encodings of UTF-16 surrogate
// code units for in-memory .NET interop. All other malformed byte sequences
// throw std::invalid_argument. Network and JSON decoders still enforce UTF-8.
/// 序数(Ordinal)比較用に大文字小文字を畳み込んだ文字列を返す（.NET の OrdinalIgnoreCase 相当）。
std::string fold_ordinal(std::string_view text);
/// 大文字小文字を無視した序数比較で等しいかを返す。
bool equals_ordinal_ignore_case(std::string_view left, std::string_view right);
/// equals_ordinal_ignore_case と整合する、大文字小文字を無視したハッシュ値を返す。
std::size_t hash_ordinal_ignore_case(std::string_view text);
// The comparison result is -1, 0, or 1.
/// 大文字小文字を無視した序数比較。結果は -1, 0, 1。
int compare_ordinal_ignore_case(std::string_view left, std::string_view right);
/// 序数比較。結果は -1, 0, 1。
int compare_ordinal(std::string_view left, std::string_view right);

/// .NET の char.IsWhiteSpace と同じ空白文字かを判定する。
constexpr bool is_dotnet_whitespace(char32_t character) noexcept {
    return (character >= 9 && character <= 13) || character == 32 ||
        character == 0x85 || character == 0xa0 || character == 0x1680 ||
        (character >= 0x2000 && character <= 0x200a) || character == 0x2028 ||
        character == 0x2029 || character == 0x202f || character == 0x205f ||
        character == 0x3000;
}

// An empty or default-initialized view also represents .NET null here.
/// 空、または全て .NET 空白文字なら true（string.IsNullOrWhiteSpace 相当）。
bool is_null_or_whitespace(std::string_view text);
// Trim returns a view into the input.
/// 前後の .NET 空白を除いたビューを返す（入力への参照）。
std::string_view trim(std::string_view text);
/// 先頭の .NET 空白を除いたビューを返す（入力への参照）。
std::string_view trim_start(std::string_view text);
/// 末尾の .NET 空白を除いたビューを返す（入力への参照）。
std::string_view trim_end(std::string_view text);
/// UTF-16 コード単位数での長さ（.NET の string.Length 相当）を返す。
std::size_t utf16_length(std::string_view text);

// Take at most max_code_units. A boundary may leave a surrogate unpaired.
/// UTF-16 コード単位で先頭 max_code_units 個までを切り出す。
std::string utf16_prefix(std::string_view text, std::size_t max_code_units);
// As in .NET Substring, both start and length must fit within the input.
// An out-of-bounds range throws std::out_of_range.
/**
 * @brief UTF-16 コード単位の位置・長さで部分文字列を切り出す（.NET の Substring 相当）。
 * @throws std::out_of_range 範囲が入力に収まらない場合。
 */
std::string utf16_substring(std::string_view text, std::size_t start, std::size_t length);

} // namespace seamless::gameshared
