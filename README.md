# DilanSyslogHmi

A Windows desktop application that receives syslog messages over TCP and UDP, stores them, and helps you to filter, color, query and understand them. Built with WPF and .NET 10. It was called SyslogHmi until version 1.0.0; see the [changelog](CHANGELOG.md).

## What it does

- **Receives** RFC 3164 and RFC 5424 messages over UDP and TCP (one message per line or octet counting). A text that is not syslog is kept too.
- **Stores every trace** in a local SQLite database. The list shows the last ones (100,000 by default); **Search all stored** applies the same filters to everything.
- **Follows the last traces live, or stays still** while you look at one, without losing what arrives.
- **Filters** by hostname, application, message, severity, one or several facilities, and dates.
- **Colors** the traces with rules that combine as many filters as you need.
- **Queries** with SQL, read-only, with examples to start from.
- **Answers questions** about the traces with an AI model that you run in LM Studio, Ollama or a similar program.
- **Imports** CSV files with traces captured somewhere else.
- **Runs as a Windows service**, if you want, with a web page to see the traces from a browser.
- **Connects to that service**, here or in another computer, to work with its traces from the application.
- **Exports** what you see to CSV, CSV for Excel, JSON lines or the original text.
- **Remembers** columns, filters, ports, and the size and position of the window.

## Install

Download the zip from [Releases](https://github.com/dilandau2001/DilanSyslogHmi/releases), extract it and run `DilanSyslogHmi.exe`. It needs Windows 10 or later and the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

The traces, rules and settings of version 1.0.0 are kept: the data folder is still `%APPDATA%\SyslogHmi`. The models that 1.0.0 downloaded to its `Models` folder are no longer used, and you can delete them.

To build it:

```powershell
git clone https://github.com/dilandau2001/DilanSyslogHmi.git
cd DilanSyslogHmi
dotnet run --project SyslogHmi/SyslogHmi.csproj
```

## Use

Leave the mouse over any button, tab or box to see what it does or the format it expects.

1. Check the ports (TCP 601 and UDP 514 by default) and press **Start**.
2. Point your devices to this computer, or press **Send test traces**.

### Messages

The list has two modes, above it. `F8` changes from one to the other.

- **Live**: the last traces are always in view, newest on top.
- **Paused**: nothing moves. The traces are still received and stored, and a button says how many are new. Press it to add them above; the trace you are looking at stays where it is.

Choosing a trace, scrolling down or sorting by a column pauses the list. To go back, press **Live**: it removes the selection and the order. A third click on the header of a column also removes the order.

The list keeps the last 100,000 traces. In **Settings** you can choose up to 2,000,000; each 100,000 use about 40 MB of memory. All are stored anyway.

The text filters accept several lines: a trace passes if it contains any of them. Right-click the list to choose the columns. **Clear list** only empties the list; the traces stay in the database.

### Import CSV

**Import CSV...**, in Messages, adds the traces of a file to the database, so you can filter, color, query and ask about them like the others.

- The first line has to be the names of the columns. Only `Message` is needed; the others are `Timestamp`, `Hostname`, `AppName`, `ProcessId`, `MessageId`, `Severity`, `Facility` and `FullMessage`. Common names of other programs also work: `Date` and `Time`, `Host`, `Level`, `Priority`...
- The separator can be a comma, a semicolon, a tab or `|`.
- A date without time zone is taken as local time. Dates such as `05/06/2026` are read as your Windows writes them; `2026-06-05 10:00:00` has no doubt.
- The column **Source** keeps the name of the file. It is hidden at first: right-click the list to show it. **Delete imported traces** in Settings removes them and leaves the received ones.

### Color Rules

1. Press **New rule**, or click an existing one to edit it.
2. Press **Add filter** and choose a field: severity, facility, hostname, application, message, process ID, message ID or original text. Add as many as you need.
3. Choose the **Background** and **Text** colors, from the palette or as `#RRGGBB`, and press **Save rule**.

A trace has to pass all the filters of the rule. In severity and facility you can check several values, and one is enough. The texts can be compared with contains, does not contain, is, is not, starts with, ends with, or a regular expression.

For example, *Hostname contains `web`*, *Application is `nginx`* and *Severity Error or Critical* colors only the serious problems of nginx on the web servers.

If several rules match a trace, the first active one in the list gives the colors. Use the arrows to sort them and the switch to turn one off.

### SQL Analysis

Only one `SELECT` at a time, on a read-only connection. The table is `SyslogMessages`:

| Column | Content |
| --- | --- |
| `Id` | Order of arrival |
| `Timestamp`, `ReceivedTime` | Date of the device and date of arrival, UTC, as `2026-01-31T18:05:00.0000000Z` |
| `Hostname`, `AppName`, `ProcessId`, `MessageId` | Origin |
| `Severity`, `SeverityName` | 0 Emergency to 7 Debug, -1 unknown |
| `Facility`, `FacilityName` | 0 Kernel to 23 Local7, -1 unknown |
| `Message`, `FullMessage` | Text, and original message |
| `Source` | File of the imported traces; empty for the received ones |

The dates are text, so compare them with `strftime` in the same format, not with `datetime`:

```sql
SELECT Hostname, COUNT(*) AS Errors FROM SyslogMessages
WHERE Severity BETWEEN 0 AND 3
  AND ReceivedTime >= strftime('%Y-%m-%dT%H:%M:%S', 'now', '-1 hour')
GROUP BY Hostname ORDER BY Errors DESC
```

### AI Chat

1. In LM Studio, load a model that supports tools, with 8,000 tokens of context or more, and start its server.
2. In **Settings**, check the address (`http://localhost:1234/v1` for LM Studio, `http://localhost:11434/v1` for Ollama) and press **Test connection**.
3. Ask in **AI Chat**. Each query the model runs is shown and can be opened in SQL Analysis.

The model can only read. If the server is another computer, the traces it reads are sent there; the application warns you.

### Storage

Without limits, the traces are kept for ever and the database grows until the disk is full. In **Settings**, **Old traces**, you can choose:

| Option | What it does |
| --- | --- |
| **Days to keep** | Older traces leave the database, in whole days since they arrived |
| **Largest size in MB** | When the database passes it, the oldest traces leave until a tenth is free. Checked every minute |
| **Clean**, **At** | How often, and at what hour, the traces past their days leave. If the computer was off, it is done when it starts |
| **Save the old traces to files** | Before leaving, they are saved to a file for each day, such as `syslog_2026-12-14.csv.gz`. Without this they are deleted for good |
| **Compression** | Best, about 6 times smaller; fast, about 4 times; or none |
| **Days to keep the files**, **Their largest size** | When to delete those files for good. By default, never |

- With days and size, the first one reached applies. For a service, choose always a size: it is what protects the disk.
- Below the options you can see how much the traces take each day, and what the days you choose need.
- To see old traces again, use **Import CSV...** with their file, compressed or not.
- The traces are received as usual during a cleaning. If it is cut half way, it goes on later without losing or repeating any trace.
- If the files cannot be written, nothing is deleted, the application says so and tries again.
- For the imported traces the days count from the import, not from the date of the trace.

### Windows service and web page

Optional. The application works on its own, with its window, as long as you do not need this. The service is for a computer that has to receive traces always, also with nobody logged in.

1. It needs the **ASP.NET Core Runtime 10**, from the [same page](https://dotnet.microsoft.com/download/dotnet/10.0) as the Desktop Runtime.
2. In **Settings**, **Windows service**, choose the port and a password and press **Install service**. Windows asks for permission.
3. Press **Open web page**, or go to `http://localhost:8514`.

What to know:

- The service uses the ports, so the application stops listening. To see the traces of the service from the application, [connect to it](#the-application-connected-to-a-service).
- The service has its own database, in `%ProgramData%\DilanSyslogHmi`, which only administrators and the service can read. The color rules are copied the first time; from then on, edit them in the web page.
- With **Other computers can open the web page** it uses `https://` with a certificate made by this computer, so the browser warns the first time. To use your own, replace `web.pfx` (without password) in the data folder and restart the service.
- The installer opens the Windows firewall for the service in private and domain networks, unless it only receives from this computer and the page is not shared.
- After a new version or a change of ports or reception, press **Update service**.
- A new service takes the options of **Old traces** of the application. Later, change them in the **Storage** tab of its web page, or in Settings connected to it; updating it does not touch them. Who has the password can change them, so each change is written in the Windows event log.
- The folder of the files with old traces is only chosen when installing: `.\DilanSyslogService.exe install --archive D:\Logs`.
- Uninstalling it keeps its traces.

### The application connected to a service

The button **This computer**, at the top right, chooses whose traces the window shows: its own, or those of a service.

1. Press it and write the address of the service and its password. For the service of this computer the address is already there; for another one it is `https://server:8514`, and the service needs **Other computers can open the web page**.
2. The first time, the application shows the fingerprint of the certificate. Compare it with the one the browser shows on the computer of the service. If it changes later, the application warns you.

While it is connected:

- Messages, Color Rules, SQL Analysis, AI Chat, import and export work with the service. The list starts with its last 20,000 traces; **Search all stored** looks in all of them.
- The application does not receive traces, and its own ones stay as they were.
- In Settings, **Old traces** shows and changes the options of the service. The others are still the ones of this computer.
- The received traces of a service cannot be deleted from the application, only the imported ones.
- If the connection is lost it says so and tries again. It never shows its own traces instead.

The choice is remembered for the next time.

In a server without the application, open a window as administrator in the `Service` folder and run:

```powershell
.\DilanSyslogService.exe install
```

Run it without arguments to see the options.

## Security

- Syslog has neither passwords nor encryption: anyone who reaches the ports can send false traces. Limit who can with the Windows firewall, or accept only this computer in **Settings**.
- The database is not encrypted.
- The application only sends the password of a service over `https`, or inside the same computer, and stores it encrypted for your Windows user.
- The web page of the service asks for a password and limits the attempts. The service runs with its own account, without administrator rights.
- The API key of the model server is stored encrypted for your Windows user.

## Problems

- **Could not open the port**: another program uses it. Choose another one.
- **The service does not start**: the reason is in the Windows event log, in Application, source `DilanSyslogService`.
- **No traces arrive**: check that Start is pressed, the address and port in the device, and the Windows firewall.

## Development

| Project | Content |
| --- | --- |
| `SyslogHmi` | The Windows application |
| `SyslogService` | The Windows service, its web page and its installer |
| `SyslogCore` | Reception, storage, rules, import and export, for both |
| `SyslogHmiTests` | Tests |

```powershell
dotnet test
```

Write each change in [CHANGELOG.md](CHANGELOG.md). The version is the `<Version>` of `Directory.Build.props`. A push to `master` with a version that has no release yet publishes it. Set the variable `DILAN_SYSLOG_DATA` to use another data folder.

## License

See [LICENSE.txt](LICENSE.txt).
