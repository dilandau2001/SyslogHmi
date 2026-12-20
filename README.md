# DilanSyslogHmi

![The Messages tab, live, with color rules and the detail of a trace](docs/images/live-messages.png)

A Windows desktop application that receives syslog messages over TCP and UDP, stores them, and helps you to filter, color, query and understand them. Built with WPF and .NET 10. It was called SyslogHmi until version 1.0.0; see the [changelog](CHANGELOG.md).

## What it does

- **Receives** RFC 3164 and RFC 5424 messages over UDP and TCP (one message per line or octet counting). A text that is not syslog is kept too.
- **Stores every trace** in a local SQLite database. The list shows the last ones (100,000 by default); **Search all stored** applies the same filters to everything.
- **Follows the last traces live, or stays still** while you look at one, without losing what arrives.
- **Filters** by hostname, application, message, severity, one or several facilities, and dates.
- **Colors** the traces with rules that combine as many filters as you need, with and / or.
- **Queries** with SQL, read-only, with examples to start from.
- **Answers questions** about the traces with an AI model that you run in LM Studio, Ollama or a similar program.
- **Imports** CSV files with traces captured somewhere else.
- **Runs as a Windows service**, if you want, with a web page to see the traces from a browser.
- **Connects to that service**, here or in another computer, to work with its traces from the application.
- **Exports** what you see to CSV, CSV for Excel, JSON lines or the original text.
- **Sends each trace where you want**: a pipeline of inputs, filters, tabs, databases, files and other syslog servers.
- **Stores in several databases at once**: the local one, other SQLite files, SQL Server, PostgreSQL and MySQL or MariaDB.
- **Two modes**: **Live** watches the traces as they arrive; **Analysis** reads stored traces, from any of those databases or a CSV file, and filters, shows, exports or copies them.
- **Remembers** columns, filters, ports, and the size and position of the window.

## Install

Download the zip from [Releases](https://github.com/dilandau2001/SyslogHmi/releases), extract it and run `DilanSyslogHmi.exe`. It needs Windows 10 or later and the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

The traces, rules and settings of version 1.0.0 are kept: the data folder is still `%APPDATA%\SyslogHmi`. The models that 1.0.0 downloaded to its `Models` folder are no longer used, and you can delete them.

To build it:

```powershell
git clone https://github.com/dilandau2001/SyslogHmi.git
cd SyslogHmi
dotnet run --project SyslogHmi/SyslogHmi.csproj
```

## Use

Leave the mouse over any button, tab or box to see what it does or the format it expects. **About**, at the top right, or `F1`, shows the version, the data folder and the links to this page, the [wiki](https://github.com/dilandau2001/SyslogHmi/wiki) and the releases. **Copy details** there copies what to write when you report a problem.

<img src="docs/images/about.png" alt="The About window" width="380">

1. Press **Start**. It listens on TCP 601 and UDP 514; to change them, choose the **Input** box in the **Pipeline** tab.
2. Point your devices to this computer, or press **Send test traces**.

At the top, **Live** and **Analysis** choose what the window does. Each one has its own tabs:

| Mode | Tabs |
| --- | --- |
| **Live** | A tab for each **Show in tab** box of the pipeline (**Messages** at first), Pipeline, Color Rules, Settings |
| **Analysis** | A tab for each result of the analysis pipeline, SQL Analysis, AI Chat, Analysis pipeline, Color Rules, Settings |

The reception goes on while you are in Analysis.

Each **Show in tab** box of the pipeline is a tab at the top, like **Errors** here:

![A second live tab with the errors only](docs/images/live-errors-tab.png)

### Messages

The list has two modes, above it. `F8` changes from one to the other.

- **Live**: the last traces are always in view, newest on top.
- **Paused**: nothing moves. The traces are still received and stored, and a button says how many are new. Press it to add them above; the trace you are looking at stays where it is.

Choosing a trace, scrolling down or sorting by a column pauses the list. To go back, press **Live**: it removes the selection and the order. A third click on the header of a column also removes the order.

The list keeps the last 100,000 traces. In the properties of its **Show in tab** box you can choose up to 2,000,000; each 100,000 use about 40 MB of memory. All are stored anyway.

The text filters accept several lines: a trace passes if it contains any of them. Right-click the list to copy the chosen traces (the message, the original text or the visible columns) and to choose the columns. **Clear list** only empties the list; the traces stay in the database.

Drag the tabs at the top to put them in order, or right-click one to move it. Live and Analysis remember their own order.

### Import CSV

**Import CSV...**, in Messages, adds the traces of a file to the database, so you can filter, color, query and ask about them like the others.

- The first line has to be the names of the columns. Only `Message` is needed; the others are `Timestamp`, `Hostname`, `AppName`, `ProcessId`, `MessageId`, `Severity`, `Facility` and `FullMessage`. Common names of other programs also work: `Date` and `Time`, `Host`, `Level`, `Priority`...
- The separator can be a comma, a semicolon, a tab or `|`.
- A date without time zone is taken as local time. Dates such as `05/06/2026` are read as your Windows writes them; `2026-06-05 10:00:00` has no doubt.
- The column **Source** keeps the name of the file. It is hidden at first: right-click the list to show it. **Delete imported traces**, in the local **Store in DB** box of the pipeline, removes them and leaves the received ones.

### Color Rules

![Color rules: the first one that matches gives its colors](docs/images/color-rules.png)

1. Press **New rule**, or click an existing one to edit it.
2. Press **Add filter** and choose a field: severity, facility, hostname, application, message, process ID, message ID, original text, or the date of the trace or of its reception. Add as many as you need.
3. Choose the **Background** and **Text** colors, from the palette or as `#RRGGBB`, and press **Save rule**.

Choose whether a trace has to pass **all** the filters of the rule (and) or **any** of them (or). In severity and facility you can check several values, and one is enough. The texts can be compared with contains, does not contain, is, is not, starts with, ends with, or a regular expression.

For example, *Hostname contains `web`*, *Application is `nginx`* and *Severity Error or Critical* colors only the serious problems of nginx on the web servers.

If several rules match a trace, the first active one in the list gives the colors. Use the arrows to sort them and the switch to turn one off.

### SQL Analysis

![SQL Analysis: traces and errors of each host](docs/images/analysis-sql.png)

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

![The local Store in DB box, with its limits](docs/images/pipeline-local-database.png)

Each **Store in DB** box of the pipeline stores in one database. With several boxes, the traces go to several databases at once.

| Database | Properties |
| --- | --- |
| **Local database** | The one of the application, used by Search all stored. Only one box can use it. It shows how much it takes, and has Clean now, Delete imported and Delete all |
| **SQLite file** | Any other `.db` file, with its own limits |
| **SQL Server**, **PostgreSQL**, **MySQL or MariaDB** | Connection string, password and table. **Test connection** checks them. The table and its index are made if they are not there. Only days to keep |

- The password is written in its own box, never in the connection string. It is kept encrypted for your Windows user, and it is not written in `.pipeline.json` files nor sent to the web page.
- If a database does not answer, the traces wait in memory, the box shows the problem and it tries again.
- In a server database, the traces older than the days to keep are deleted every hour.

Without limits, the traces are kept for ever and the database grows until the disk is full. The local database and SQLite files have these limits, in the properties of their box:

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

### Pipeline

![A live pipeline: debug traces out, errors in their own tab, and a second database in SQL Server](docs/images/pipeline-sql-server.png)

The **Pipeline** tab draws the way of the traces: boxes joined by arrows, from the inputs to the outputs. The left panel has the boxes, the middle one is the canvas, and the right one shows the properties of the box you choose.

- Drag a box to the canvas, or press its **+**. Drag from the circle on the right of a box to another box to join them. **Delete** removes the selected box or arrow.
- **Apply** puts it in use; until then nothing changes. **Discard changes** goes back to the one in use, and **Default** to the first one: Input → Show in tab + Store in DB in the local database, which is what the application always did.
- **Save as...** and **Open...** keep pipelines in `.pipeline.json` files.
- Each box shows its traces: a tab, those in its list; the local database, the stored ones; the others, those that entered since the reception started. Problems, such as a box that is not joined or two inputs on the same port, are listed before you can apply.

| Box | What it does | Properties |
| --- | --- | --- |
| **Input** | Receives traces. There can be several, each with its own ports | TCP and UDP ports, only from this computer |
| **Discard filter** | Takes out the traces that meet its conditions, all or any of them; the rest go on | Conditions, as in the color rules |
| **Filter** | Lets through only the traces that meet its conditions, all or any of them. To mix both, put one filter after another | Conditions |
| **Show in tab** | A live tab at the top of the window, next to the others | Name, how many traces it keeps; in a service, also how many it keeps there |
| **Store in DB** | Stores in a database: see [Storage](#storage) | Database, its connection and its limits |
| **Store in file** | Writes text files, like the file sinks of Serilog | Folder, name, a new file each hour, day or month, largest size, files and days to keep, format: text with a template, CSV, JSON lines or the original text |
| **Resend** | Sends the traces to another syslog server | Address, port, UDP or TCP (octet counting), format: original, RFC 5424 or RFC 3164 |

What to know:

- A trace that arrives to a box by two ways goes in once, and once in each database.
- A filter can look for one thing **or** another. The one below keeps the traces with any of two texts:

![A filter box with two conditions, where any of them is enough](docs/images/pipeline-filter.png)

- Files are named like `syslog-20261215.log`, then `syslog-20261215_001.log` when the size is reached. After a restart they go on in the same file. Only the files of the box are deleted by its limits.
- If a file cannot be written or the other server does not answer, the traces wait in memory, the problem is shown and it tries again every few seconds.
- In a service, the files are written inside its own `Files` folder, in `%ProgramData%\DilanSyslogHmi`. The pipeline can only name folders inside it.
- Each change of the pipeline of a service is written in its Windows event log. New ports of a service may need a rule in the Windows firewall.
- A Resend to its own input is refused, because the traces would go round for ever.

### Analysis

![An analysis pipeline: failed logins to a results tab and to a SQLite file](docs/images/analysis-pipeline.png)

In **Analysis**, the **Analysis pipeline** tab says what to read and where the results go, and **Run**, at the top, runs it. It runs what the canvas shows, also before Apply.

| Box | What it does |
| --- | --- |
| **Source** | Reads the last traces of the local database, a SQLite file, a server database or a CSV file. Property: how many; 0 is all of them |
| **Discard filter**, **Filter** | As in Live |
| **Show in tab** | A tab with the results, at the top. It does not change until the next Run |
| **Store in file** | Exports the results to files |
| **Copy to DB** | Copies the results to another database, such as a SQLite file to send to someone |

The default one shows the last traces of the local database in **Stored traces**.

![The results of the analysis in their own tab](docs/images/analysis-results.png)

**SQL Analysis** and **AI Chat** have a choice of database above them: the local database, or a Source of the analysis pipeline. With SQL Server, PostgreSQL or MySQL, the queries are written in its SQL and the AI only runs queries, also read-only.

### Windows service and web page

Optional. The application works on its own, with its window, as long as you do not need this. The service is for a computer that has to receive traces always, also with nobody logged in.

1. It needs the **ASP.NET Core Runtime 10**, from the [same page](https://dotnet.microsoft.com/download/dotnet/10.0) as the Desktop Runtime.
2. In **Settings**, **Windows service**, choose the port and a password and press **Install service**. Windows asks for permission. The service takes the live pipeline of the application: its ports and the limits of the local database.
3. Press **Open web page**, or go to `http://localhost:8514`.

What to know:

- The service uses the ports, so the application stops listening. To see the traces of the service from the application, [connect to it](#the-application-connected-to-a-service).
- The service has its own database, in `%ProgramData%\DilanSyslogHmi`, which only administrators and the service can read. The color rules are copied the first time; from then on, edit them in the web page.
- With **Other computers can open the web page** it uses `https://` with a certificate made by this computer, so the browser warns the first time. To use your own, replace `web.pfx` (without password) in the data folder and restart the service.
- The installer opens the Windows firewall for the service in private and domain networks, unless it only receives from this computer and the page is not shared.
- After a new version or a change of ports or reception, press **Update service**.
- Later, change its limits in the **Storage** tab of its web page, or in the local Store in DB box of its pipeline from the application connected to it; updating it does not touch them. Who has the password can change them, so each change is written in the Windows event log.
- The folder of the files with old traces is only chosen when installing: `.\DilanSyslogService.exe install --archive D:\Logs`.
- Uninstalling it keeps its traces.

### The application connected to a service

The button **This computer**, at the top right, chooses whose traces the window shows: its own, or those of a service.

1. Press it and write the address of the service and its password. For the service of this computer the address is already there; for another one it is `https://server:8514`, and the service needs **Other computers can open the web page**.
2. The first time, the application shows the fingerprint of the certificate. Compare it with the one the browser shows on the computer of the service. If it changes later, the application warns you.

While it is connected:

- Messages, Color Rules, SQL Analysis, AI Chat, import and export work with the service. The list starts with its last 20,000 traces; **Search all stored** looks in all of them.
- The application does not receive traces, and its own ones stay as they were.
- The received traces of a service cannot be deleted from the application, only the imported ones.
- The Pipeline tab edits the pipeline of the service, with its ports, databases and limits. The web page shows its live tabs too: choose one instead of **Stored traces** at the top of Messages.
- Analysis still reads the databases of this computer.
- If the connection is lost it says so and tries again. It never shows its own traces instead.

The choice is remembered for the next time.

In a server without the application, open a window as administrator in the `Service` folder and run:

```powershell
.\DilanSyslogService.exe install
```

Run it without arguments to see the options.

## Security

- Syslog has neither passwords nor encryption: anyone who reaches the ports can send false traces. Limit who can with the Windows firewall, or accept only this computer in the **Input** box.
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
