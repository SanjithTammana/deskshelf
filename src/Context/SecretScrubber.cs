using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace DeskShelf.Context;

/// <summary>
/// 4-stage deterministic local secret scrubber and PII redactor (&lt; 1 ms on 2 KB snapshots,
/// O(n) worst case via SearchValues prefilter + RegexOptions.NonBacktracking + linear PEM scan).
/// </summary>
internal static class SecretScrubber
{
    private const string Base62Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    // Stage A — case-insensitive literal prefilter covering provider prefixes, auth headers, and assignment keys.
    private static readonly SearchValues<string> PrefilterTokens = SearchValues.Create(
        new[]
        {
            "ghp_", "gho_", "ghu_", "ghs_", "ghr_", "github_pat_", "glpat-", "hf_",
            "sk-", "sk_live_", "rk_live_", "sk_prod_", "rk_prod_", "sk_test_", "rk_test_",
            "akia", "asia", "xox", "xapp-", "eyj", "-----begin", "aiza",
            "bearer ", "basic ", "private-", "x-amz-", "x-goog-", "sig=", "sig:", "signature",
            "api", "token", "secret", "pass", "auth", "cred", "key", "pwd", "session", "csrf", "nonce"
        },
        StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "AK" + "IAIOSFODNN7EXAMPLE",
        "014df517-39d1-4453-b7b3-9930c563627c",
        "example", "placeholder", "changeme", "your_api_key", "your-api-key",
        "sample", "dummy", "faketoken", "redacted"
    };

    private static readonly HashSet<string> SensitiveUrlParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "X-Amz-Signature", "X-Amz-Credential", "X-Amz-Security-Token", "AWSAccessKeyId", "Signature",
        "X-Goog-Signature", "X-Goog-Credential", "X-Goog-Algorithm",
        "sig", "sastoken", "hmac", "auth", "authorization",
        "apikey", "api_key", "api-key", "key", "secret", "token",
        "access_token", "refresh_token", "id_token", "bearer_token",
        "session", "session_id", "sessionid", "sid",
        "csrf", "csrf_token", "nonce", "code", "code_verifier", "code_challenge",
        "password", "passwd", "pwd", "jwt", "client_secret", "private_key",
        "reset_token", "invite_token", "verify_token", "ical", "cal_token", "share_token", "sharing_key"
    };

    private static readonly HashSet<string> SemanticAllowlistParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "v", "list", "index", "t", "q", "query", "page", "offset", "limit",
        "sort", "order", "filter", "tab", "ref", "lang", "hl", "gl", "type"
    };

    private static readonly HashSet<string> BenignStateValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "closed", "all", "merged", "draft"
    };

    // Stage B — strictly RegexOptions.NonBacktracking (guaranteed O(n), zero ReDoS).
    private static readonly RegexOptions Nb = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
    private static readonly RegexOptions NbCi = Nb | RegexOptions.IgnoreCase;

    private static readonly Regex RxGitHubPat = new(@"\b(gh[pousr]_[0-9A-Za-z]{36})\b", Nb);
    private static readonly Regex RxGitHubPatTruncated = new(@"\b(gh[pousr]_[0-9A-Za-z]{12,35})\b", Nb);
    private static readonly Regex RxGitHubFineGrained = new(@"\b(github_pat_[0-9A-Za-z_]{40,90})\b", Nb);
    private static readonly Regex RxGitLabPat = new(@"\b(glpat-[0-9A-Za-z_-]{20,64})\b", Nb);
    private static readonly Regex RxHfToken = new(@"\b(hf_[0-9A-Za-z]{24,64})\b", Nb);
    private static readonly Regex RxOpenAi = new(@"\b(sk-(?:proj|svcacct|admin)-(?:[A-Za-z0-9_-]{74}|[A-Za-z0-9_-]{20}T3BlbkFJ[A-Za-z0-9_-]{20})|sk-[A-Za-z0-9]{20}T3BlbkFJ[A-Za-z0-9]{20})\b", Nb);
    private static readonly Regex RxAnthropic = new(@"\b(sk-ant-(?:api03|admin01)-[A-Za-z0-9_-]{60,120})\b", Nb);
    private static readonly Regex RxAnthropicOauth = new(@"\b(sk-ant-oat0[12]-[A-Za-z0-9_-]{40,140})\b", Nb);
    private static readonly Regex RxAwsKeyId = new(@"\b((?:AKIA|ASIA)[0-9A-Z]{16})\b", Nb);
    private static readonly Regex RxStripe = new(@"\b((?:sk|rk)_(?:live|prod|test)_[0-9A-Za-z]{10,99})\b", Nb);
    private static readonly Regex RxSlack = new(@"\b(xox[baprs]-[0-9A-Za-z-]{10,120}|xoxe\.xox[bp]-\d-[0-9A-Za-z]{80,200}|xapp-[A-Z0-9]-[0-9A-Za-z_-]{30,120})\b", Nb);
    private static readonly Regex RxGoogleApi = new(@"\b(AIza[0-9A-Za-z_-]{35})\b", Nb);
    private static readonly Regex RxJwt = new(@"\b(ey[A-Za-z0-9_-]{12,}\.ey[A-Za-z0-9/_-]{12,}\.(?:[A-Za-z0-9/_-]{8,}={0,2})?)\b", Nb);
    private static readonly Regex RxAuthHeader = new(@"\b(Bearer|Basic)\s+([A-Za-z0-9_\-.+/=]{16,512})", NbCi);
    private static readonly Regex RxGenericKv = new(@"(?:access_?token|api_?key|auth_?token|client_?secret|password|passwd|secret|token|sig|signature)[""']?\s*[:=]\s*[""']?([A-Za-z0-9_\-.+/=]{16,160})[""']?", NbCi);

    // Stage C — PII regexes (ALWAYS run regardless of Stage A prefilter).
    private static readonly Regex RxCardCandidate = new(@"(?:\d[ -]*){13,19}", Nb);
    private static readonly Regex RxSsnFormatted = new(@"\b(\d{3}-\d{2}-\d{4})\b", Nb);
    private static readonly Regex RxSsnRaw = new(@"\b(\d{9})\b", Nb);
    private static readonly Regex RxPhone = new(@"(?:\+\d{1,3}[\s.-]\(?\d{2,4}\)?[\s.-]\d{3,4}[\s.-]\d{3,4}|\(\d{3}\)\s?\d{3}-\d{4}|\b[2-9]\d{2}-[2-9]\d{2}-\d{4}\b)", Nb);
    private static readonly Regex RxEmail = new(@"[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9.-]{1,253}\.[A-Za-z]{2,24}", Nb);
    private static readonly Regex RxUuid = new(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", Nb);
    private static readonly Regex RxUrlToken = new(@"[a-zA-Z][a-zA-Z0-9+.-]{1,12}://[^\s""'<>]+", Nb);

    private static readonly Regex RxGcalPrivate = new(@"(calendar\.google\.com/calendar/ical/)([^/]+)(/private-)([^/]+)(/basic\.ics)", NbCi);
    private static readonly Regex RxSlackWebhook = new(@"(hooks\.slack\.com/services/)([A-Za-z0-9]+/[A-Za-z0-9]+/[A-Za-z0-9]+)", NbCi);
    private static readonly Regex RxDiscordWebhook = new(@"(discord(?:app)?\.com/api/webhooks/\d+/)([A-Za-z0-9_-]{40,})", NbCi);
    private static readonly Regex RxDataUri = new(@"data:[a-z0-9.+-]+/[a-z0-9.+-]+;base64,[A-Za-z0-9+/=_-]+", NbCi);

    /// <summary>Scrubs secrets, PII, and sensitive URL components from free text BEFORE truncation.</summary>
    public static string ScrubText(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var s = input;

        // Replace inline base64 data URIs cleanly first so they do not bloat entropy checks.
        if (s.Contains("data:", StringComparison.OrdinalIgnoreCase) && s.Contains(";base64,", StringComparison.OrdinalIgnoreCase))
            s = RxDataUri.Replace(s, "[DATA_URI]");

        // Stage D runs unconditionally for any embedded URLs (covers ?query, #fragment, userinfo, and webhook paths).
        if (s.Contains("://", StringComparison.Ordinal) || s.Contains("%3a%2f%2f", StringComparison.OrdinalIgnoreCase))
            s = ScrubEmbeddedUrls(s);

        // Stage B runs when Stage A literal prefilter hits (case-insensitive SIMD scan).
        if (s.AsSpan().ContainsAny(PrefilterTokens))
        {
            s = ScrubPemBlocks(s);
            s = RxGitHubPat.Replace(s, m =>
            {
                var tok = m.Groups[1].Value;
                if (tok.StartsWith("ghp_", StringComparison.Ordinal) && !VerifyGitHubCrc32(tok))
                    return tok; // Respect CRC32 gate for intact 40-char ghp_ tokens (F7).
                return "[GITHUB_TOKEN]";
            });
            s = RxGitHubPatTruncated.Replace(s, "[GITHUB_TOKEN]");
            s = RxGitHubFineGrained.Replace(s, m => ShannonEntropy(m.Groups[1].ValueSpan) >= 3.5 ? "[GITHUB_TOKEN]" : m.Value);
            s = RxGitLabPat.Replace(s, "[GITLAB_TOKEN]");
            s = RxHfToken.Replace(s, "[HF_TOKEN]");
            s = RxAnthropicOauth.Replace(s, m => IsRealCandidate(m.Groups[1].ValueSpan, 3.5) ? "[ANTHROPIC_KEY]" : m.Value);
            s = RxAnthropic.Replace(s, m => IsRealCandidate(m.Groups[1].ValueSpan, 3.5) ? "[ANTHROPIC_KEY]" : m.Value);
            s = RxOpenAi.Replace(s, m => IsRealCandidate(m.Groups[1].ValueSpan, 3.5) ? "[OPENAI_KEY]" : m.Value);
            s = RxAwsKeyId.Replace(s, m =>
            {
                var tok = m.Groups[1].Value;
                return Stopwords.Contains(tok) ? tok : "[AWS_KEY_ID]";
            });
            s = RxStripe.Replace(s, "[STRIPE_KEY]");
            s = RxSlack.Replace(s, m => IsRealCandidate(m.Groups[1].ValueSpan, 3.0) ? "[SLACK_TOKEN]" : m.Value);
            s = RxGoogleApi.Replace(s, m => IsRealCandidate(m.Groups[1].ValueSpan, 3.0) ? "[GOOGLE_API_KEY]" : m.Value);
            s = RxJwt.Replace(s, m =>
            {
                var tok = m.Groups[1].Value;
                return LooksLikeJwtHeader(tok) ? "[JWT]" : tok;
            });
            s = RxAuthHeader.Replace(s, m =>
            {
                var val = m.Groups[2].Value;
                if (IsBenignToken(val)) return m.Value;
                return m.Groups[1].Value + " [REDACTED]";
            });
            s = RxGenericKv.Replace(s, m =>
            {
                var val = m.Groups[1].Value;
                if (IsBenignToken(val)) return m.Value;
                var threshold = IsBase64Like(val) ? 4.2 : 3.5;
                if (ShannonEntropy(val.AsSpan()) < threshold) return m.Value;
                return m.Value.Replace(val, "REDACTED", StringComparison.Ordinal);
            });
        }

        // Stage C (PII) ALWAYS runs regardless of Stage A prefilter hits.
        s = ScrubCreditCards(s);
        s = ScrubSsn(s);
        s = ScrubPhones(s);
        s = ScrubEmails(s);

        return s;
    }

    /// <summary>Scrubs a standalone URL (userinfo, sensitive paths, query, SPA #/route?query, nested redirects, plus Stage B/C).</summary>
    public static string ScrubUrl(string? url) => ScrubUrlCore(url, depth: 0);

    private static string ScrubUrlCore(string? url, int depth)
    {
        if (string.IsNullOrEmpty(url)) return "";
        var s = url.Trim();

        // Decode %3A%2F%2F-encoded scheme delimiters when checking nested URLs (F-C04).
        var schemeIdx = s.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx < 0)
        {
            if (depth < 2 && s.Contains("%3a%2f%2f", StringComparison.OrdinalIgnoreCase))
            {
                var decoded = SafeUnescape(s);
                if (!string.Equals(decoded, s, StringComparison.Ordinal))
                    return ScrubUrlCore(decoded, depth + 1);
            }
            return ScrubText(s);
        }

        // 1. Mask RFC 3986 userinfo (user:pass@host) while keeping host/path intact.
        var authorityStart = schemeIdx + 3;
        var authorityEnd = s.Length;
        for (var i = authorityStart; i < s.Length; i++)
        {
            var c = s[i];
            if (c is '/' or '?' or '#') { authorityEnd = i; break; }
        }
        var atIdx = s.LastIndexOf('@', authorityEnd - 1, authorityEnd - authorityStart);
        if (atIdx > authorityStart)
        {
            var userInfo = s.AsSpan(authorityStart, atIdx - authorityStart);
            var colonIdx = userInfo.IndexOf(':');
            if (colonIdx >= 0)
                s = string.Concat(s.AsSpan(0, authorityStart), "REDACTED:REDACTED", s.AsSpan(atIdx));
            else
                s = string.Concat(s.AsSpan(0, authorityStart), "REDACTED", s.AsSpan(atIdx));
        }

        // 2. Sensitive capability-URL paths (Google Calendar private iCal, Slack/Discord webhooks).
        s = RxGcalPrivate.Replace(s, "$1[REDACTED]$3[REDACTED]$5");
        s = RxSlackWebhook.Replace(s, "$1[REDACTED]");
        s = RxDiscordWebhook.Replace(s, "$1[REDACTED]");

        // 3. Scrub ?query and #fragment (handling SPA hash routes like #/oauth/callback?access_token=...).
        var hashIdx = s.IndexOf('#');
        var queryIdx = s.IndexOf('?');
        var baseEnd = s.Length;
        if (queryIdx >= 0 && queryIdx < baseEnd) baseEnd = queryIdx;
        if (hashIdx >= 0 && hashIdx < baseEnd) baseEnd = hashIdx;

        var basePart = s[..baseEnd];
        var queryPart = "";
        var fragmentPart = "";

        if (queryIdx >= 0 && (hashIdx < 0 || queryIdx < hashIdx))
        {
            var qEnd = hashIdx >= 0 ? hashIdx : s.Length;
            queryPart = "?" + ScrubKvSegment(s[(queryIdx + 1)..qEnd], depth);
        }
        if (hashIdx >= 0)
        {
            var frag = s[(hashIdx + 1)..];
            var fragQ = frag.IndexOf('?');
            if (fragQ >= 0)
                fragmentPart = "#" + frag[..(fragQ + 1)] + ScrubKvSegment(frag[(fragQ + 1)..], depth);
            else
                fragmentPart = "#" + ScrubKvSegment(frag, depth);
        }

        var assembled = basePart + queryPart + fragmentPart;
        // Ensure URL paths & allowlisted params ALSO pass Stage B/C secret & PII checks (F-C03).
        return depth == 0 ? ScrubTextNoUrlRecursion(assembled) : assembled;
    }

    private static string ScrubTextNoUrlRecursion(string s)
    {
        if (s.AsSpan().ContainsAny(PrefilterTokens))
        {
            s = ScrubPemBlocks(s);
            s = RxGitHubPat.Replace(s, m =>
            {
                var tok = m.Groups[1].Value;
                if (tok.StartsWith("ghp_", StringComparison.Ordinal) && !VerifyGitHubCrc32(tok)) return tok;
                return "[GITHUB_TOKEN]";
            });
            s = RxGitHubPatTruncated.Replace(s, "[GITHUB_TOKEN]");
            s = RxGitHubFineGrained.Replace(s, m => ShannonEntropy(m.Groups[1].ValueSpan) >= 3.5 ? "[GITHUB_TOKEN]" : m.Value);
            s = RxGitLabPat.Replace(s, "[GITLAB_TOKEN]");
            s = RxHfToken.Replace(s, "[HF_TOKEN]");
            s = RxAnthropicOauth.Replace(s, m => IsRealCandidate(m.Groups[1].ValueSpan, 3.5) ? "[ANTHROPIC_KEY]" : m.Value);
            s = RxAnthropic.Replace(s, m => IsRealCandidate(m.Groups[1].ValueSpan, 3.5) ? "[ANTHROPIC_KEY]" : m.Value);
            s = RxOpenAi.Replace(s, m => IsRealCandidate(m.Groups[1].ValueSpan, 3.5) ? "[OPENAI_KEY]" : m.Value);
            s = RxAwsKeyId.Replace(s, m => Stopwords.Contains(m.Groups[1].Value) ? m.Groups[1].Value : "[AWS_KEY_ID]");
            s = RxStripe.Replace(s, "[STRIPE_KEY]");
            s = RxSlack.Replace(s, m => IsRealCandidate(m.Groups[1].ValueSpan, 3.0) ? "[SLACK_TOKEN]" : m.Value);
            s = RxGoogleApi.Replace(s, m => IsRealCandidate(m.Groups[1].ValueSpan, 3.0) ? "[GOOGLE_API_KEY]" : m.Value);
            s = RxJwt.Replace(s, m => LooksLikeJwtHeader(m.Groups[1].Value) ? "[JWT]" : m.Groups[1].Value);
            s = RxAuthHeader.Replace(s, m => IsBenignToken(m.Groups[2].Value) ? m.Value : m.Groups[1].Value + " [REDACTED]");
            s = RxGenericKv.Replace(s, m =>
            {
                var val = m.Groups[1].Value;
                if (IsBenignToken(val)) return m.Value;
                var threshold = IsBase64Like(val) ? 4.2 : 3.5;
                return ShannonEntropy(val.AsSpan()) < threshold ? m.Value : m.Value.Replace(val, "REDACTED", StringComparison.Ordinal);
            });
        }
        s = ScrubCreditCards(s);
        s = ScrubSsn(s);
        s = ScrubPhones(s);
        s = ScrubEmails(s);
        return s;
    }

    private static string ScrubEmbeddedUrls(string s)
    {
        return RxUrlToken.Replace(s, m => ScrubUrlCore(m.Value, depth: 0));
    }

    private static string ScrubKvSegment(string segment, int depth)
    {
        if (segment.Length == 0) return "";
        if (!segment.Contains('=')) return segment;
        var pairs = segment.Split('&');
        for (var i = 0; i < pairs.Length; i++)
        {
            var eq = pairs[i].IndexOf('=');
            if (eq <= 0) continue;
            var rawKey = pairs[i][..eq];
            var rawVal = pairs[i][(eq + 1)..];
            var key = SafeUnescape(rawKey);
            var val = SafeUnescape(rawVal);

            // Recursively scrub nested redirect URLs (F-C04).
            if (depth < 2 && (val.Contains("://", StringComparison.Ordinal) || val.Contains("%3a%2f%2f", StringComparison.OrdinalIgnoreCase)))
            {
                var nested = ScrubUrlCore(val, depth + 1);
                if (!string.Equals(nested, val, StringComparison.Ordinal))
                    pairs[i] = rawKey + "=" + nested;
                continue;
            }

            // Disambiguate GitHub ?state=open vs OAuth ?state=<csrf-nonce>.
            if (key.Equals("state", StringComparison.OrdinalIgnoreCase))
            {
                if (!BenignStateValues.Contains(val) || val.Length >= 12)
                    pairs[i] = rawKey + "=REDACTED";
                continue;
            }

            if (SensitiveUrlParams.Contains(key))
            {
                if (val.Length > 0) pairs[i] = rawKey + "=REDACTED";
                continue;
            }

            if (SemanticAllowlistParams.Contains(key)) continue;

            // Fallback: unknown high-entropy query/fragment param >= 24 chars (skip UUIDs).
            if (val.Length >= 24 && !RxUuid.IsMatch(val))
            {
                var h = ShannonEntropy(val.AsSpan());
                var threshold = IsHexString(val.AsSpan()) ? 3.3 : 4.0;
                if (h >= threshold) pairs[i] = rawKey + "=REDACTED";
            }
        }
        return string.Join('&', pairs);
    }

    private static string SafeUnescape(string s)
    {
        try { return Uri.UnescapeDataString(s); }
        catch { return s; }
    }

    // Linear O(n) PEM span redactor — replaces {0,8192} NFA-bloated regex; handles truncated headers to EOF.
    private static string ScrubPemBlocks(string s)
    {
        const string beginMarker = "-----BEGIN";
        var idx = s.IndexOf(beginMarker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return s;

        var sb = new StringBuilder(s.Length);
        var cursor = 0;
        while (idx >= 0)
        {
            var headerEnd = s.IndexOf("-----", idx + beginMarker.Length, StringComparison.Ordinal);
            if (headerEnd < 0)
            {
                // Partial/truncated header right at EOF — stop without over-redacting unrelated prose unless PRIVATE KEY.
                break;
            }
            var headerSlice = s.AsSpan(idx, headerEnd + 5 - idx);
            if (!headerSlice.Contains("PRIVATE KEY".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                var nextPos = headerEnd + 5;
                sb.Append(s, cursor, nextPos - cursor);
                cursor = nextPos;
                idx = s.IndexOf(beginMarker, cursor, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            sb.Append(s, cursor, idx - cursor);
            sb.Append("[PRIVATE_KEY]");

            var endMarker = s.IndexOf("-----END", headerEnd + 5, StringComparison.OrdinalIgnoreCase);
            if (endMarker < 0)
            {
                // Truncated PEM inside 1.5–1.8 KB excerpt: redact safely to EOF.
                return sb.ToString();
            }
            var closeEnd = s.IndexOf("-----", endMarker + 8, StringComparison.Ordinal);
            if (closeEnd < 0) return sb.ToString();
            cursor = closeEnd + 5;
            idx = s.IndexOf(beginMarker, cursor, StringComparison.OrdinalIgnoreCase);
        }
        sb.Append(s, cursor, s.Length - cursor);
        return sb.ToString();
    }

    private static string ScrubCreditCards(string s)
    {
        if (!s.AsSpan().ContainsAnyInRange('0', '9')) return s;
        return RxCardCandidate.Replace(s, m =>
        {
            // Ensure candidate is not embedded inside a longer digit run.
            if (m.Index > 0 && char.IsAsciiDigit(s[m.Index - 1])) return m.Value;
            var end = m.Index + m.Length;
            if (end < s.Length && char.IsAsciiDigit(s[end])) return m.Value;

            Span<int> digits = stackalloc int[19];
            var count = 0;
            foreach (var ch in m.ValueSpan)
            {
                if (ch is ' ' or '-') continue;
                if (!char.IsAsciiDigit(ch) || count >= 19) return m.Value;
                digits[count++] = ch - '0';
            }
            if (count < 13) return m.Value;
            if (!IsValidCardIinAndLength(digits[..count])) return m.Value;
            if (AllSameDigit(digits[..count])) return m.Value;
            if (!PassesLuhn(digits[..count])) return m.Value;

            // IMEI collision guard (15 digits + Luhn).
            if (count == 15 && HasNearbyKeyword(s, m.Index, end, 24, "imei", "serial", "device"))
                return m.Value;

            return "[CREDIT_CARD]";
        });
    }

    private static bool IsValidCardIinAndLength(ReadOnlySpan<int> d)
    {
        var len = d.Length;
        var p1 = d[0];
        var p2 = p1 * 10 + d[1];
        var p3 = p2 * 10 + d[2];
        var p4 = p3 * 10 + d[3];
        var p6 = (p4 * 10 + d[4]) * 10 + d[5];

        if (p1 == 4 && (len == 13 || len == 16 || len == 19)) return true; // Visa
        if ((p2 is >= 51 and <= 55 || p4 is >= 2221 and <= 2720) && len == 16) return true; // Mastercard
        if ((p2 == 34 || p2 == 37) && len == 15) return true; // Amex
        if ((p4 == 6011 || p2 == 65 || p3 is >= 644 and <= 649 || p6 is >= 622126 and <= 622925) && len is >= 16 and <= 19)
            return true; // Discover
        return false;
    }

    private static bool AllSameDigit(ReadOnlySpan<int> d)
    {
        for (var i = 1; i < d.Length; i++)
            if (d[i] != d[0]) return false;
        return true;
    }

    private static bool PassesLuhn(ReadOnlySpan<int> d)
    {
        var sum = 0;
        var dbl = false;
        for (var i = d.Length - 1; i >= 0; i--)
        {
            var v = d[i];
            if (dbl)
            {
                v *= 2;
                if (v > 9) v -= 9;
            }
            sum += v;
            dbl = !dbl;
        }
        return sum % 10 == 0;
    }

    private static string ScrubSsn(string s)
    {
        if (!s.AsSpan().ContainsAnyInRange('0', '9')) return s;
        s = RxSsnFormatted.Replace(s, m =>
        {
            var idx = m.Index;
            var end = idx + m.Length;
            if ((idx > 0 && (char.IsAsciiDigit(s[idx - 1]) || s[idx - 1] == '-' || char.IsAsciiLetter(s[idx - 1]))) ||
                (end < s.Length && (char.IsAsciiDigit(s[end]) || s[end] == '-' || char.IsAsciiLetter(s[end]))))
                return m.Value;
            return IsValidSsnDigits(m.ValueSpan[0..3], m.ValueSpan[4..6], m.ValueSpan[7..11]) ? "[SSN]" : m.Value;
        });

        // Unformatted 9-digit form ONLY with explicit proximity keyword within ±32 chars.
        s = RxSsnRaw.Replace(s, m =>
        {
            var idx = m.Index;
            var end = idx + m.Length;
            if (!HasNearbyKeyword(s, idx, end, 32, "ssn", "social security", "ss#", "tin")) return m.Value;
            return IsValidSsnDigits(m.ValueSpan[0..3], m.ValueSpan[3..5], m.ValueSpan[5..9]) ? "[SSN]" : m.Value;
        });
        return s;
    }

    private static bool IsValidSsnDigits(ReadOnlySpan<char> area, ReadOnlySpan<char> group, ReadOnlySpan<char> serial)
    {
        if (!int.TryParse(area, out var a) || !int.TryParse(group, out var g) || !int.TryParse(serial, out var s))
            return false;
        if (a == 0 || a == 666 || a >= 900) return false;
        if (g == 0 || s == 0) return false;
        return true;
    }

    private static string ScrubPhones(string s)
    {
        if (!s.AsSpan().ContainsAnyInRange('0', '9')) return s;
        return RxPhone.Replace(s, m =>
        {
            var idx = m.Index;
            var end = idx + m.Length;
            // Avoid redacting inside UUIDs / hex strings / URLs / semvers.
            if (idx > 0 && (char.IsAsciiLetterOrDigit(s[idx - 1]) || s[idx - 1] is '.' or '/')) return m.Value;
            if (end < s.Length && (char.IsAsciiLetterOrDigit(s[end]) || s[end] is '-' or '.')) return m.Value;
            return "[PHONE]";
        });
    }

    private static string ScrubEmails(string s)
    {
        if (!s.Contains('@')) return s;
        return RxEmail.Replace(s, m =>
        {
            var val = m.Value;
            var idx = m.Index;
            var end = idx + m.Length;
            // Preserve git SSH remotes and already-masked userinfo (REDACTED@host).
            if (val.StartsWith("git@", StringComparison.OrdinalIgnoreCase) ||
                val.StartsWith("REDACTED@", StringComparison.OrdinalIgnoreCase)) return val;
            return "[EMAIL]";
        });
    }

    private static bool HasNearbyKeyword(string s, int start, int end, int window, params string[] keywords)
    {
        var lo = Math.Max(0, start - window);
        var hi = Math.Min(s.Length, end + window);
        var slice = s.AsSpan(lo, hi - lo);
        foreach (var kw in keywords)
            if (slice.Contains(kw.AsSpan(), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool VerifyGitHubCrc32(string token)
    {
        if (token.Length != 40 || !token.StartsWith("ghp_", StringComparison.Ordinal)) return false;
        Span<byte> payload = stackalloc byte[30];
        for (var i = 0; i < 30; i++) payload[i] = (byte)token[4 + i];
        var crc = ComputeCrc32(payload);
        var encoded = ToBase62Padded6(crc);
        return token.AsSpan(34, 6).SequenceEqual(encoded);
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var j = 0; j < 8; j++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    internal static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    internal static string ToBase62Padded6(uint value)
    {
        Span<char> buf = stackalloc char[6];
        for (var i = 5; i >= 0; i--)
        {
            buf[i] = Base62Alphabet[(int)(value % 62)];
            value /= 62;
        }
        return new string(buf);
    }

    private static bool LooksLikeJwtHeader(string token)
    {
        var dot = token.IndexOf('.');
        if (dot <= 4) return false;
        var part = token[..dot].Replace('-', '+').Replace('_', '/');
        var pad = (4 - part.Length % 4) % 4;
        if (pad > 0) part += new string('=', pad);
        try
        {
            var bytes = Convert.FromBase64String(part);
            return bytes.Length >= 2 && bytes[0] == (byte)'{' && bytes[1] == (byte)'"';
        }
        catch { return false; }
    }

    private static bool IsRealCandidate(ReadOnlySpan<char> span, double minEntropy)
    {
        if (IsBenignToken(span.ToString())) return false;
        return ShannonEntropy(span) >= minEntropy;
    }

    private static bool IsBenignToken(string val)
    {
        if (Stopwords.Contains(val)) return true;
        if (val.StartsWith('$') || val.StartsWith('<') || val.StartsWith("{{")) return true;
        if (RxUuid.IsMatch(val)) return true;
        if (val.StartsWith("sha256-", StringComparison.OrdinalIgnoreCase) ||
            val.StartsWith("sha384-", StringComparison.OrdinalIgnoreCase) ||
            val.StartsWith("sha512-", StringComparison.OrdinalIgnoreCase)) return true;

        var sp = val.AsSpan();
        var hasDigit = false;
        var hasUpper = false;
        var hasLower = false;
        var hasSym = false;
        foreach (var ch in sp)
        {
            if (char.IsAsciiDigit(ch)) hasDigit = true;
            else if (char.IsAsciiLetterLower(ch)) hasLower = true;
            else if (char.IsAsciiLetterUpper(ch)) hasUpper = true;
            else hasSym = true;
        }
        // Only suppress pure camelCase code identifiers (zero digits, zero symbols, length > 24).
        if (!hasDigit && !hasSym && hasUpper && hasLower && sp.Length > 24) return true;
        if (IsSequentialOrRepeated(sp)) return true;
        return false;
    }

    private static bool IsHexString(ReadOnlySpan<char> sp)
    {
        foreach (var ch in sp)
            if (!Uri.IsHexDigit(ch)) return false;
        return sp.Length > 0;
    }

    private static bool IsBase64Like(string val) =>
        val.Contains('+') || val.Contains('/') || val.Contains('=');

    private static bool IsSequentialOrRepeated(ReadOnlySpan<char> sp)
    {
        if (sp.Length < 8) return false;
        var same = true;
        var asc = true;
        var desc = true;
        for (var i = 1; i < sp.Length; i++)
        {
            if (sp[i] != sp[i - 1]) same = false;
            if (sp[i] != sp[i - 1] + 1) asc = false;
            if (sp[i] != sp[i - 1] - 1) desc = false;
            if (!same && !asc && !desc) return false;
        }
        return true;
    }

    internal static double ShannonEntropy(ReadOnlySpan<char> data)
    {
        if (data.Length == 0) return 0;
        Span<int> counts = stackalloc int[128];
        var other = 0;
        foreach (var ch in data)
        {
            if (ch < 128) counts[ch]++;
            else other++;
        }
        var len = (double)data.Length;
        var h = 0.0;
        for (var i = 0; i < 128; i++)
        {
            var c = counts[i];
            if (c == 0) continue;
            var p = c / len;
            h -= p * Math.Log2(p);
        }
        if (other > 0)
        {
            var p = other / len;
            h -= p * Math.Log2(p);
        }
        return h;
    }
}
