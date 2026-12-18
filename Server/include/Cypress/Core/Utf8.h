#pragma once
#include <windows.h>
#include <string>

namespace Cypress::Utf8
{
	inline bool IsValid(const std::string& s)
	{
		const unsigned char* p = reinterpret_cast<const unsigned char*>(s.data());
		size_t n = s.size();
		size_t i = 0;
		while (i < n)
		{
			unsigned char c = p[i];
			if (c < 0x80) { ++i; continue; }

			size_t extra;
			unsigned char lo = 0x80;
			unsigned char hi = 0xBF;
			if (c >= 0xC2 && c <= 0xDF) extra = 1;
			else if (c == 0xE0) { extra = 2; lo = 0xA0; }
			else if (c >= 0xE1 && c <= 0xEC) extra = 2;
			else if (c == 0xED) { extra = 2; hi = 0x9F; }
			else if (c >= 0xEE && c <= 0xEF) extra = 2;
			else if (c == 0xF0) { extra = 3; lo = 0x90; }
			else if (c >= 0xF1 && c <= 0xF3) extra = 3;
			else if (c == 0xF4) { extra = 3; hi = 0x8F; }
			else return false;

			if (i + extra >= n) return false;
			if (p[i + 1] < lo || p[i + 1] > hi) return false;
			for (size_t k = 2; k <= extra; ++k)
				if (p[i + k] < 0x80 || p[i + k] > 0xBF) return false;
			i += extra + 1;
		}
		return true;
	}

	// Replace malformed UTF-8 bytes so strings can safely be embedded in JSON.
	inline std::string Sanitize(const std::string& s)
	{
		std::string out;
		out.reserve(s.size());
		size_t i = 0;
		while (i < s.size())
		{
			unsigned char c = (unsigned char)s[i];
			if (c < 0x80) { out.push_back((char)c); ++i; continue; }

			size_t extra;
			unsigned char lo = 0x80;
			unsigned char hi = 0xBF;
			bool valid = true;
			if (c >= 0xC2 && c <= 0xDF) extra = 1;
			else if (c == 0xE0) { extra = 2; lo = 0xA0; }
			else if (c >= 0xE1 && c <= 0xEC) extra = 2;
			else if (c == 0xED) { extra = 2; hi = 0x9F; }
			else if (c >= 0xEE && c <= 0xEF) extra = 2;
			else if (c == 0xF0) { extra = 3; lo = 0x90; }
			else if (c >= 0xF1 && c <= 0xF3) extra = 3;
			else if (c == 0xF4) { extra = 3; hi = 0x8F; }
			else { valid = false; extra = 0; }

			if (valid)
			{
				if (i + extra >= s.size()) valid = false;
				else if ((unsigned char)s[i + 1] < lo || (unsigned char)s[i + 1] > hi) valid = false;
				else
				{
					for (size_t k = 2; k <= extra; ++k)
					{
						unsigned char cc = (unsigned char)s[i + k];
						if (cc < 0x80 || cc > 0xBF) { valid = false; break; }
					}
				}
			}

			if (valid)
			{
				out.append(s, i, extra + 1);
				i += extra + 1;
			}
			else
			{
				out.append("\xEF\xBF\xBD"); // U+FFFD replacement character
				++i;
			}
		}
		return out;
	}

	inline std::string TryCodePageToUtf8(const std::string& s, UINT codePage)
	{
		if (s.empty()) return {};
		int wlen = MultiByteToWideChar(codePage, MB_ERR_INVALID_CHARS, s.data(), (int)s.size(), nullptr, 0);
		if (wlen <= 0) return {};
		std::wstring wide(wlen, L'\0');
		if (MultiByteToWideChar(codePage, MB_ERR_INVALID_CHARS, s.data(), (int)s.size(), wide.data(), wlen) <= 0)
			return {};
		int ulen = WideCharToMultiByte(CP_UTF8, 0, wide.data(), wlen, nullptr, 0, nullptr, nullptr);
		if (ulen <= 0) return {};
		std::string out(ulen, '\0');
		if (WideCharToMultiByte(CP_UTF8, 0, wide.data(), wlen, out.data(), ulen, nullptr, nullptr) <= 0)
			return {};
		return out;
	}

	// Legacy launchers wrote stdin using the Windows ANSI/OEM code page. Accept
	// both that and proper UTF-8, normalizing the result to UTF-8 for the engine.
	inline std::string NormalizeFromLegacy(const std::string& s)
	{
		if (s.empty() || IsValid(s)) return s;
		std::string converted = TryCodePageToUtf8(s, CP_ACP);
		if (!converted.empty()) return converted;
		converted = TryCodePageToUtf8(s, CP_OEMCP);
		if (!converted.empty()) return converted;
		return Sanitize(s);
	}
}
