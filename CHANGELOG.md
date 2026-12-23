# Changelog

## 1.0.2 - Unreleased

### Added

- **All or any** in the filters of the pipeline and in the color rules: a trace has to meet every condition (and), or one of them is enough (or), for example one text or another.
- **Date** and **Received** in those filters: from one minute to another, or without one of the two limits.
- **Copy** with the right button in the list: the message, the original text, or the visible columns with their names, of all the chosen traces.
- **Order of the tabs**: drag them, or right-click one and choose **Move left** or **Move right**. Each mode remembers its own.
- In the analysis, **Traces to read** of a Source and **Traces in the list** of a tab accept 0, which is all of them. If a tab shows fewer traces than it got, the result says it.

### Changed

- The boxes of the pipeline show what there is from the start: a tab, the traces in its list; the local database, the stored ones. The inputs and filters still count from the moment the reception starts. **Clear list** leaves its tab at 0 and does not change the number of the database.
- In Settings, **Save** and **Discard changes** are only enabled when something has changed.

### Removed

- The **Unknown** severity, which syslog does not have. A message with a priority that is not valid is now User and Notice, as RFC 3164 says, and an imported trace without severity is Notice. The ones already stored as Unknown change to Notice when the database is opened.

### Fixed

- In the analysis, a trace was twice in a tab when two Source boxes read the same database, for example to look for one text or another.
- A SQL query cancelled just as it started went on for ever, using a processor until the application was closed.
- With the Windows service, a trace that arrived just as the pipeline changed or a file was imported could be missing from its tab, although it was stored.

## 1.0.1 - 2026-12-20

The application is now called **DilanSyslogHmi**. Traces, rules and settings of 1.0.0 are kept.

### Added

- **AI Chat** tab: questions about the traces to a model in LM Studio, Ollama or any server with the OpenAI API. It shows each query it runs, and it can only read.
- **Settings** tab: AI model, reception and Windows service.
- **Color Rules**: rules are built with **Add filter**, combining severity, facility, hostname, application, message, process ID, message ID and original text. They can be turned off, duplicated and sorted, and show a live sample.
- **Import CSV**: adds traces captured somewhere else, to analyze them with the same tools. It understands the files of this application and the column names of other syslog programs.
- **Windows service**, optional: receives traces without the application open, and shows them in a web page with filters, color rules, SQL, import and export. It is installed from Settings. The application works as always without it.
- **Connect to a service**: the application can show the traces of a service, in this computer or another one, with all its tabs, and go back to its own with one button.
- **Live and Paused** in Messages. Live always shows the last traces. Paused leaves the list still, to look at a trace while others arrive: they wait in a button that adds them above without moving the one you are looking at. Choosing a trace, scrolling or sorting pauses; `F8` changes the mode.
- **Facility** filter in Messages, with several values at once.
- **Search all stored**: applies the filters to the whole database, not only to the loaded traces.
- **Old traces**: limits by days and by size, when to clean, and files for what leaves the database: one for each day, compressed or not, with their own limits. They can be imported back. In the Store in DB box of the pipeline, and in the new **Storage** tab of the web page of the service.
- A warning when the disk of the traces is almost full.
- **Export** to CSV, CSV for Excel, JSON lines and original text, also from SQL Analysis.
- The columns, filters, ports and window are remembered.
- Tooltips in all the controls, with what they do or the format they expect.
- **About** window (`F1`): version, .NET and Windows, data folder, license, and links to the code, wiki, releases, changelog and to report a problem.
- **Pipeline** tab: the way of the traces drawn as boxes joined by arrows, from inputs to filters and outputs. Boxes: Input (its own ports; there can be several), Discard filter, Filter, Show in tab (each one is a tab at the top of the window), Store in DB, Store in file (rolling by hour, day or month and by size, with limits, in text with a template, CSV, JSON lines or the original) and Resend (to another syslog server by UDP or TCP). It is saved and opened as a `.pipeline.json` file. It works the same in the application and in the service; connected, the application edits the pipeline of the service, and the web page shows its live tabs. The default one does what 1.0.0 did.
- **Several databases at once**: each Store in DB box stores in the local database, a SQLite file, SQL Server, PostgreSQL or MySQL/MariaDB, with its own limits. Passwords are kept encrypted for the Windows user.
- **Live and Analysis** modes, at the top. Analysis has its own pipeline: Source boxes read the local database, a SQLite file, a server database or a CSV file; the results go to tabs, files or another database. SQL Analysis and AI Chat can query any of those databases.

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
- The reception could wait a moment, and seconds on a slow disk, while SQLite copied its log to the database file. Now it is done apart, on a connection of its own.
- RFC 3164: the time was read as UTC instead of local time, the year was wrong around New Year, and a text without header lost its first 16 characters.
- RFC 5424: the message ID was ignored, a hostname or application starting with `-` was lost, and a `]` inside the structured data cut it.

### Security

- SQL Analysis could delete data with a second statement after the `SELECT`.
- A trace could carry a formula that Excel ran when opening an exported CSV.
- The SQLite library had a known vulnerability, and was updated.

## 1.0.0 - 2026-06-08

First release: reception over TCP and UDP, SQLite storage, filters, color rules, SQL queries and CSV export.
