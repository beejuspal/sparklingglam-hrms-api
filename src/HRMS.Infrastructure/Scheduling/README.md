# Calendar implementation and data provenance

`BikramSambatCalendar` wraps the exact centrally pinned **NepDate 2.1.0** package. It targets .NET 8 / .NET Standard 2.0, works with this .NET 10 application, and has no package dependencies. Its original upstream is [RajuPrasai/NepDate](https://github.com/RajuPrasai/NepDate); the package identifies source commit `af2ec2c4365d9a4f55af43c00eae22ecdce354ad`. See the [versioned package](https://www.nuget.org/packages/NepDate/2.1.0) and [release](https://github.com/RajuPrasai/NepDate/releases/tag/v2.1.0).

The provider's supported range is BS 1901-01-01 through 2199-12-30. Gregorian bounds are derived from the installed provider, never inferred from arithmetic or older documentation comments. Every conversion validates bounds; invalid days are rejected, never normalized. Persist Gregorian `date` values; BS is an input/display representation of the same date, not a UTC timestamp. Do not use the provider's permissive string parser, built-in holiday lists, weekend assumptions, or fiscal-year helpers.

The dataset is community maintained. Provider support, round-trip checks, and independently verified published dates do not establish governmental certification of all historical or future dates. Upgrading the package requires reviewing upstream data changes and rerunning the entire supported-range tests. No future holiday dates are inferred from this conversion table.

Independent fixture sources: the Nepal Embassy's [2082 B.S. holiday publication](https://giwmscdntwo.gov.np/media/pdf_upload/%E0%A4%AC%E0%A4%BF%E0%A4%A6%E0%A4%BE%E0%A4%B9%E0%A4%B0%E0%A5%81_am0etn0.pdf) explicitly pairs BS 2082-01-01 with AD 2025-04-14. Unit tests also verify its Baishakh 22, Jestha 20, Shrawan 30 and Poush 17 dates. The [Nepal Embassy in London's 2083 list](https://uk.nepalembassy.gov.np/pages/embassy-holidays/) independently supplies BS 2083-01-01 = AD 2026-04-14 and BS 2083-02-15 = AD 2026-05-29. These publications supply date-conversion fixtures only; embassy holiday/weekend policies are not imported into the HRMS.

`ShiftWindow` resolves local shift endpoints in an explicit time zone. An end earlier than the start means the next Gregorian day. Equal endpoints are rejected. DST gaps and ambiguous endpoints require explicit configuration correction, rather than silently choosing an offset. UTC elapsed time correctly follows daylight-saving transitions between otherwise valid endpoints.

`CalendarDayRule` uses the approved precedence: special working day, then applicable mandatory or selected optional holidays, then the configured workweek. Applicable holidays with conflicting paid status require HR resolution. Neither workdays nor weekly offs imply a payroll payment policy. The caller must scope input holidays to the employee, organization and date. Fiscal and leave-year boundaries remain explicitly configured elsewhere; this engine assumes neither.

`SchedulingGate` uses a transaction-owned organization lock, shared for reads/attendance and exclusive for configuration mutations. Always acquire it before an employee attendance lock to prevent inconsistent resolution and lock-order deadlocks. Callers must use the same transaction for the gated read and resulting write.

## Third-party license

NepDate includes this MIT notice, retained here for distribution:

MIT License

Copyright (c) 2023 NepDate and contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
