// dotnet fsi tests/WpfSmoke.fsx <path-to-built-CurrencyWars.App.dll>
// Exercise the actual WPF readers without starting the app, Python, or the game.
open System
open System.IO
open System.Reflection
open System.Text
open System.Text.Json
open System.Threading.Tasks

if fsi.CommandLineArgs.Length <> 2 then failwith "Expected path to CurrencyWars.App.dll"
let app = Assembly.LoadFrom(Path.GetFullPath(fsi.CommandLineArgs[1]))
let flags = BindingFlags.NonPublic ||| BindingFlags.Public ||| BindingFlags.Instance ||| BindingFlags.Static
let property (target: obj) name = target.GetType().GetProperty(name, flags).GetValue(target)
let check condition message = if not condition then failwith message
let performance = """{"event":"performance","ocrCalls":7,"ocrSeconds":2.5,"elapsedSeconds":12,"savedFrames":24}"""

let checkStream () =
    let messages = ResizeArray<string>()
    let report = Action<obj>(fun row -> messages.Add(property row "Message" :?> string))
    let lines = [
        """{"event":"input_result","round":1,"page":"board"}"""
        """{"event":"page_confirmed","round":"bad","page":"home"}"""
        """{"event":"modifier_result","modifiers":[false]}"""
        """{"event":"investment_result","cards":null}"""
        """{"event":"performance","ocrCalls":"bad"}"""
        String.replicate (512 * 1024) "x"
        """{"event":"page_confirmed","round":2,"page":"home"}"""
        performance
        """{"status":"ok","opening":{"outcome":"miss","page":"home"}}"""
    ]
    use stream = new MemoryStream(Encoding.UTF8.GetBytes(String.concat "\n" lines))
    use reader = new StreamReader(stream)
    let read = app.GetType("CurrencyWars.App.MaaOpeningProcess").GetMethod("ReadOutputAsync", flags)
    let job = read.Invoke(null, [| reader; report |]) :?> Task<Nullable<JsonElement>>
    let result = job.GetAwaiter().GetResult()
    check (result.HasValue && result.Value.GetProperty("status").GetString() = "ok") "Lost final result"
    check (messages.Count = 2 && messages[0].Contains("首页") && messages[1].Contains("OCR 7 次")) "Unexpected progress output"

let checkSession () =
    let directory = Directory.CreateTempSubdirectory()
    try
        let path name = Path.Combine(directory.FullName, name)
        let read (rows: string[]) =
            File.WriteAllLines(path "events.jsonl", rows)
            let t = app.GetType("CurrencyWars.App.DiagnosticSession")
            Activator.CreateInstance(t, flags, null, [| box directory.FullName |], null)
        for name in ["timeout.png"; "timeout-1.png"; "timeout-2.png"; "101-home-after.png"] do
            File.WriteAllText(path name, "")
        let session = read [|
            """{"event":"page_timeout","round":1,"file":"timeout-1.png"}"""
            """{"event":"frame_saved","file":"timeout-2.png","regions":[null]}"""
            """{"event":"page_timeout","round":2,"file":"timeout-2.png"}"""
            """{"event":"page_confirmed","round":2,"action":101,"page":"home"}"""
            performance
            """{"event":"opening_result","page":"home","outcome":"miss"}"""
        |]
        let events = property session "Events" :?> System.Collections.IEnumerable |> Seq.cast<obj> |> Seq.toArray
        check (property events[0] "Frame" :?> string = "timeout-1.png") "Wrong first timeout"
        check (property events[1] "Frame" :?> string = "timeout-2.png") "Wrong second timeout"
        check (property session "PreferredFrame" :?> string = "101-home-after.png") "Stale recovered frame"
        check ((property events[3] "Label" :?> string).Contains("OCR 7 次")) "Missing diagnostics timing"
        let legacy = read [| """{"event":"page_timeout","round":1}""" |]
        check (property legacy "PreferredFrame" :?> string = "timeout.png") "Legacy timeout not found"
    finally
        directory.Delete(true)

checkStream ()
checkSession ()
printfn "WPF event and diagnostic smoke checks passed."
