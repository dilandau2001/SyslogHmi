# Changelog

## 1.0.1 - Unreleased

The application is now called **DilanSyslogHmi**. Traces, rules and settings of 1.0.0 are kept.

### Added

- **AI Chat** tab: questions about the traces to a model in LM Studio, Ollama or any server with the OpenAI API. It shows each query it runs, and it can only read.
- **Settings** tab: AI model, storage and reception.
- **Color Rules**: rules are built with **Add filter**, combining severity, facility, hostname, application, message, process ID, message ID and original text. They can be turned off, duplicated and sorted, and show a live sample.
- **Import CSV**: adds traces captured somewhere else, to analyze them with the same tools. It understands the files of this application and the column names of other syslog programs.
- **Windows service**, optional: receives traces without the application open, and shows them in a web page with filters, color rules, SQL, import and export. It is installed from Settings. The application works as always without it.
- **Connect to a service**: the application can show the traces of a service, in this computer or another one, with all its tabs, and go back to its own with one button.
- **Live and Paused** in Messages. Live always shows the last traces. Paused leaves the list still, to look at a trace while others arrive: they wait in a button that adds them above without moving the one you are looking at. Choosing a trace, scrolling or sorting pauses; `F8` changes the mode.
- **Facility** filter in Messages, with several values at once.
- **Search all stored**: applies the filters to the whole database, not only to the loaded traces.
- **Old traces**: limits by days and by size, when to clean, and files for what leaves the database: one for each day, compressed or not, with their own limits. They can be imported back. In Settings, and in the new **Storage** tab of the web page of the service.
- A warning when the disk of the traces is almost full.
- **Export** to CSV, CSV for Excel, JSON lines and original text, also from SQL Analysis.
- The columns, filters, ports and window are remembered.
- Tooltips in all the controls, with what they do or the format they expect.

### Changed

- **Clear list** only empties the list. In 1.0.0, CLEAR deleted all the stored traces without asking.
- SQL Analysis accepts one `SELECT` at a time, on a read-only connection.
- The dates are shown in local time.
- The database file returns space to the disk when many traces are deleted.
- The list can have up to 2,000,000 traces. It uses about half the memory, updates several times faster, and shows the first traces at once while it loads the others.
- Sorting by a column does not block the window, and a third click goes back to the order of arrival.
- **Auto Scroll** is replaced by the Live mode.

### Removed

- Downloading and running AI models inside the application. The `Models` folder in `%APPDATA%\SyslogHmi` is no longer used and can be deleted.

### Fixed

- The selected trace moved away when others arrived.
- The traces could not be read after number 2,147,483,647: 25 days with a thousand each second.
- Color rules on the facilities Local0 to Local7 never matched.
- Traces could be lost when stopping or closing.
- RFC 3164: the time was read as UTC instead of local time, the year was wrong around New Year, and a text without header lost its first 16 characters.
- RFC 5424: the message ID was ignored, a hostname or application starting with `-` was lost, and a `]` inside the structured data cut it.

### Security

- SQL Analysis could delete data with a second statement after the `SELECT`.
- A trace could carry a formula that Excel ran when opening an exported CSV.
- The SQLite library had a known vulnerability, and was updated.

## 1.0.0 - 2026-06-08

First release: reception over TCP and UDP, SQLite storage, filters, color rules, SQL queries and CSV export.
