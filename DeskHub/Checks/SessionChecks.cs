using DeskHub.Sessions;
using System.Runtime.InteropServices;

internal static class SessionChecks
{
    [DllImport("winsqlite3.dll")] static extern int sqlite3_open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_exec(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, nint callback, nint arg, nint error);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_close(nint db);
    static void Write(string file, string sql)
    {
        int result = sqlite3_open(file, out var db);
        try
        {
            if (result != 0 || sqlite3_exec(db, sql, 0, 0, 0) != 0) throw new IOException("Fixture failed");
        }
        finally { sqlite3_close(db); }
    }

    internal static void Run(Action<bool, string> check)
    {
        var dir = Directory.CreateTempSubdirectory("DeskHub-AI-");
        try
        {
            var root = dir.FullName;
            var quotaFile = Path.Combine(root, "orca-usage-readings.json");
            File.WriteAllText(quotaFile, """
                {"version":1,"series":{
                 "local|codex|default|weekly":{"windowMinutes":10080,"points":[[91,20,200],[95,71,200]]},
                 "local|codex|default|session":{"windowMinutes":300,"points":[[93,100,200]]},
                 "local|antigravity|default|gemini-5h":{"windowMinutes":300,"points":[[99,0,102]]},
                 "local|antigravity|default|gemini-weekly":{"windowMinutes":10080,"points":[[98,35,300]]},
                 "local|antigravity|default|3p-5h":{"windowMinutes":300,"points":[[99,56,200]]}
                }}
                """);
            check(Quota.Read(quotaFile,100,[]) == new Quota(0,29,100,65), "Per-provider usage converted to remaining");
            check(Quota.Read(quotaFile,102,[]) == new Quota(0,29,null,65) && Quota.Read(quotaFile,300,[]) == default,
                "Individual window reset clears quota");
            File.WriteAllText(quotaFile, "{");
            check(Quota.Read(quotaFile,100,[]) == default && Quota.Remaining(101,90,200,300,100)==null &&
                Quota.Remaining(40,101,200,300,100)==null, "Reject corrupt, impossible and future quota");
            var log = Path.Combine(root, "quota.jsonl");
            var tail = new CodexTail();
            File.WriteAllText(log, """
                {"timestamp":"1970-01-01T00:01:38Z","type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"window_minutes":10080,"used_percent":42.0,"resets_at":200},"secondary":{"window_minutes":300,"used_percent":3,"resets_at":120}}}}
                """ + "\n");
            var state = tail.Read(log, "test", "Test", new byte[128]);
            check(Quota.Read(quotaFile,100,[tail]) == new Quota(97,58) && state.Time == 0, "Codex log fallback independent of session status");
            var sessions = dir.CreateSubdirectory("sessions").FullName;
            var path = Path.Combine(sessions, "test.jsonl");
            var ag = Path.Combine(dir.CreateSubdirectory("antigravity").FullName, "conversation_summaries.db");
            var orca = Path.Combine(root, "agent-session-domain.db");
            Write(Path.Combine(root, "state_5.sqlite"), $$"""
                CREATE TABLE threads(id,rollout_path,name,cwd,updated_at_ms,archived,thread_source,originator,source);
                INSERT INTO threads VALUES ('c','{{path.Replace("'", "''")}}','DeskHub','',1000,0,'user','Codex Desktop','cli'),
                    ('x','','','',1000,0,'user','orca_desktop','vscode');
                """);
            Write(ag, """
                CREATE TABLE conversation_summaries(conversation_id,title,status,not_fully_idle,killed,last_modified_time,last_user_input_time,parent_conversation_id);
                INSERT INTO conversation_summaries VALUES('a','Project','CASCADE_RUN_STATUS_RUNNING',1,0,'2026-01-01 00:00:03+00:00','2026-01-01 00:00:02+00:00','');
                """);
            Write(orca, """
                CREATE TABLE agent_session_records(session_id,record_json);
                INSERT INTO agent_session_records VALUES('o','{"provider":"codex","conversationName":"Code","providerHandleChain":[{"handle":{"threadId":"x"}}]}');
                CREATE TABLE journal_chat_state(session_id,epoch,last_activity_at);
                INSERT INTO journal_chat_state VALUES('o',1,1767225603000);
                CREATE TABLE journal_items(session_id,epoch,item_id,turn_marker,hidden,sequence,sequence_index,ordinal,lifecycle_state,turn_completed_at REAL,turn_id,unverified_end,kind,turn_item_id,payload_json,message_role);
                INSERT INTO journal_items VALUES('o',1,'item',1,0,1,0,0,'running',NULL,'turn',0,'turn',NULL,NULL,NULL);
                """);
            var sources = new SessionSources(root, root, root, root);
            const long start = 1767225601000;
            var tracker = new SessionTracker(start);
            static string Event(string type, int sec) => $$"""{"timestamp":"2026-01-01T00:00:0{{sec}}Z","type":"event_msg","payload":{"type":"{{type}}","turn_id":"{{sec}}"} }""";
            File.WriteAllText(path, Event("task_complete", 0) + "\n");
            Session[] Read() => SessionTracker.Merge([.. sources.Codex(), .. sources.Antigravity(), .. sources.Orca()], start + 6000);
            var rows = Read();
            check(rows.Length == 3 && rows.Count(s => s.Active) == 2 && tracker.Observe(rows).Length == 0, "Three readers and silent historical baseline");
            File.AppendAllText(path, Event("task_started", 3) + "\n" + new string('x', 130000) + "\n" + Event("task_complete", 4));
            rows = Read();
            check(rows.All(s => s.Active) && tracker.Observe(rows).Length == 0, "Incomplete last line and large tool output");
            Write(ag, "UPDATE conversation_summaries SET status='CASCADE_RUN_STATUS_IDLE',last_modified_time='2026-01-01 00:00:04+00:00'");
            check(sources.Antigravity().Single().Active, "Idle with work pending is not done");
            Write(ag, "UPDATE conversation_summaries SET not_fully_idle=0");
            Write(orca, "UPDATE journal_items SET lifecycle_state='completed',turn_completed_at=1767225604000");
            File.AppendAllText(path, "\n");
            var alerts = tracker.Observe(Read());
            check(alerts.Length == 3 && alerts.Count(s => s.State == Session.Ended) == 1, "Three simultaneous completions");
            check(tracker.Observe([]).Length == 0 && tracker.Observe(Read()).Length == 0, "Reconnect without duplicate alerts");
            File.AppendAllText(path, Event("turn_aborted", 5) + "\n");
            Write(ag, "UPDATE conversation_summaries SET killed=1");
            Write(orca, "UPDATE journal_items SET lifecycle_state='interrupted'");
            rows = Read();
            check(rows.All(s => s.State == Session.Stopped) && tracker.Observe(rows).Length == 0, "Aborts never report success");
            File.AppendAllText(path, Event("task_started", 6) + "\n" + Event("task_complete", 7) + "\n");
            check(tracker.Observe(Read()).Single().Source == "Codex", "Next fast turn of the same session");
            var hosted = sources.Orca().Single();
            check(SessionTracker.Merge([hosted with { Source = "Codex" }, hosted], start).Single().Source == "Orca", "Deduplicate provider and host");
            var inputs = new SessionTracker(start);
            Write(orca, """
                UPDATE journal_items SET lifecycle_state='running',turn_completed_at=NULL;
                INSERT INTO journal_items VALUES('o',1,'q',0,0,2,0,1,'pending',NULL,NULL,0,'question','item',
                    '{"observedAt":1767225602000,"body":{"questions":[{},{}]}}',NULL);
                INSERT INTO journal_items VALUES('o',1,'hidden',0,1,3,0,2,'pending',NULL,NULL,0,'approval','item',NULL,NULL);
                INSERT INTO journal_items VALUES('o',1,'stale',0,0,4,0,3,'pending',NULL,NULL,0,'question','prior',NULL,NULL);
                """);
            var pending = sources.Orca().Single();
            check(pending.State == Session.Waiting && pending.Questions == 2 && pending.RequestId == "q" &&
                inputs.Observe([pending]).Length == 1, "One prompt for a two-question Orca item on the running turn");
            var provider = pending with { Source = "Codex", RequestId = "", State = Session.Running, Time = pending.Time + 1 };
            var shared = new SessionTracker(start);
            shared.Observe([provider]);
            check(shared.Observe(SessionTracker.Merge([pending, provider], start + 6000)).Single() == pending,
                "Provider heartbeat cannot hide an Orca question");
            check(new SessionTracker(start + 1500).Observe([pending]).Length == 0, "No replay of pre-start questions");
            Write(orca, "UPDATE journal_chat_state SET last_activity_at=1767225604000");
            check(inputs.Observe(sources.Orca()).Length == 0, "Activity does not repeat a question");
            Write(orca, "UPDATE journal_items SET hidden=0 WHERE item_id='hidden'");
            check(inputs.Observe(sources.Orca()).Single().RequestId == "hidden", "Second request in same turn");
            Write(orca, "UPDATE journal_items SET lifecycle_state='cancelled' WHERE item_id='hidden'");
            check(inputs.Observe(sources.Orca()).Length == 0, "Earlier request stays silent");
            Write(orca, "UPDATE journal_items SET lifecycle_state='resolved' WHERE item_id='q'");
            check(sources.Orca().Single().State == Session.Running && inputs.Observe(sources.Orca()).Length == 0,
                "Resolved, cancelled and previous-turn prompts do not block the turn");
            Write(orca, "UPDATE journal_items SET lifecycle_state='completed',turn_completed_at=1767225605000 WHERE item_id='item'");
            check(inputs.Observe(sources.Orca()).Single().State == Session.Complete && inputs.Observe(sources.Orca()).Length == 0,
                "Completion still notifies once after questions");
            // A submitted follow-up can precede the next turn marker by a full poll.
            var followUp = new SessionTracker(start);
            Write(orca, """
                UPDATE journal_items SET lifecycle_state='running',turn_completed_at=NULL WHERE item_id='item';
                """);
            followUp.Observe(sources.Orca());
            Write(orca, """
                UPDATE journal_items SET lifecycle_state='completed',turn_completed_at=1767225605399 WHERE item_id='item';
                UPDATE journal_chat_state SET last_activity_at=1767225605403;
                INSERT INTO journal_items VALUES('o',1,'next-message',0,0,5,0,4,NULL,NULL,NULL,0,'message',NULL,NULL,'user');
                """);
            var submitting = sources.Orca().Single();
            var premature = followUp.Observe([submitting]);
            check(submitting.State == Session.Running && premature.Length == 0,
                $"Follow-up before next turn must be silent (state={submitting.State}, alerts={premature.Length})");
            Write(orca, """
                INSERT INTO journal_items VALUES('o',1,'next-turn',1,0,6,0,5,'pending',NULL,'next',0,'turn',NULL,NULL,NULL);
                UPDATE journal_chat_state SET last_activity_at=1767225606961;
                """);
            foreach (string status in new[] { "pending", "waiting", "running" })
            {
                Write(orca, $"UPDATE journal_items SET lifecycle_state='{status}' WHERE item_id='next-turn'");
                var starting = sources.Orca().Single();
                check(starting.State == Session.Running && followUp.Observe([starting]).Length == 0,
                    $"Orca {status} without a user request does not notify");
            }
            Write(orca, """
                INSERT INTO journal_items VALUES('o',1,'steer',0,0,7,0,6,NULL,NULL,NULL,0,'message','next-turn',NULL,'user');
                INSERT INTO journal_items VALUES('o',1,'deleted',0,1,8,0,7,NULL,NULL,NULL,0,'message',NULL,NULL,'user');
                UPDATE journal_items SET lifecycle_state='completed' WHERE item_id='next-turn';
                UPDATE journal_chat_state SET last_activity_at=1767225607161;
                """);
            check(followUp.Observe(sources.Orca()).Length == 0, "Activity alone cannot date an Orca completion");
            Write(orca, "UPDATE journal_items SET turn_completed_at=1767225607161 WHERE item_id='next-turn'");
            check(followUp.Observe(sources.Orca()).Single().State == Session.Complete && followUp.Observe(sources.Orca()).Length == 0,
                "A fast real completion still notifies once after steering or hidden input");
            Write(orca, "UPDATE journal_chat_state SET last_activity_at=1767225610000");
            var refreshed = sources.Orca().Single();
            check(refreshed.State == Session.Complete && refreshed.Time == 1767225607161 &&
                new SessionTracker(1767225608000).Observe([refreshed]).Length == 0,
                "REAL completion time survives later activity without replay on startup");
            Write(orca, """
                UPDATE agent_session_records SET record_json='{"provider":"codex","lastTurn":{"state":"open"}}';
                """);
            check(sources.Orca().Single().State == Session.Running, "Open Orca record supersedes a completed marker");

            // Extended journal_chat_state incremental cache must pick up renames in agent_session_records
            // even when journal_chat_state columns do not change on a completed session.
            var orcaExtDir = dir.CreateSubdirectory("orca-ext").FullName;
            var orcaExt = Path.Combine(orcaExtDir, "agent-session-domain.db");
            Write(orcaExt, """
                PRAGMA journal_mode=WAL;
                CREATE TABLE agent_session_records(session_id TEXT PRIMARY KEY,record_json TEXT);
                INSERT INTO agent_session_records VALUES('s1','{"provider":"antigravity","conversationName":"旧标题"}');
                CREATE TABLE journal_chat_state(session_id TEXT PRIMARY KEY,epoch TEXT,last_activity_at INTEGER,last_sequence INTEGER,derived_turn_item_id TEXT);
                INSERT INTO journal_chat_state VALUES('s1','e1',1767225605000,10,'t1');
                CREATE TABLE journal_items(session_id,epoch,item_id,turn_marker,hidden,sequence,sequence_index,ordinal,lifecycle_state,turn_completed_at REAL,turn_id,unverified_end,kind,turn_item_id,payload_json,message_role);
                INSERT INTO journal_items VALUES('s1','e1','t1',1,0,10,0,0,'completed',1767225605000,'turn1',0,'turn',NULL,NULL,NULL);
                """);
            var extSources = new SessionSources(root, root, orcaExtDir, root);
            check(extSources.Orca().Single().Title == "旧标题", "Extended Orca cache loads initial title");
            Write(orcaExt, """
                UPDATE agent_session_records SET record_json='{"provider":"antigravity","conversationName":"定时推送优化","conversationNameSource":"user"}' WHERE session_id='s1';
                """);
            check(extSources.Orca().Single().Title == "定时推送优化", "Extended Orca cache refreshes renamed title without journal_chat_state change");
            var workDb = Path.Combine(dir.CreateSubdirectory(".workbuddy").FullName, "workbuddy.db");
            Write(workDb, """
                CREATE TABLE sessions(id,title,custom_title,status,last_activity_at,created_at,deleted_at);
                INSERT INTO sessions VALUES ('w','Project','Custom','running',1767225603000,1,NULL),
                    ('hidden','Old',NULL,'archived',1767225603000,1,NULL),
                    ('removed','Deleted',NULL,'completed',1767225603000,1,1);
                """);
            var cache = dir.CreateSubdirectory(".dsh/storages/session_projcache/sessions");
            var file = Path.Combine(cache.FullName, "session-example.json");
            void Harness(long prompt, string seq, string kind, int tick)
            {
                var record = new { record = new { rows = new {
                    turnBoundary = new { val = new { openTurnStartSeq = seq == "null" ? (int?)null : 42, lastStepBoundary = new { kind } } },
                    sessionListMetadata = new { val = new { lastPromptAt = prompt } },
                    title = new { val = "Harness" }
                } } };
                File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(record));
                File.SetLastWriteTimeUtc(file, DateTimeOffset.FromUnixTimeMilliseconds(start + tick * 1000).UtcDateTime);
            }
            Harness(start - 5000, "null", "end", 1);
            File.Copy(file, Path.Combine(cache.FullName, "subagent.json"));
            var buddy = sources.WorkBuddy().Single();
            check(buddy.Active && buddy.Title == "Custom" && tracker.Observe([buddy, sources.DeepSeek().Single()]).Length == 0,
                "WorkBuddy excludes archived and deleted, old Harness cache writes stay silent");
            Harness(start + 1000, "open", "end", 2);
            var harness = sources.DeepSeek().Single();
            check(harness.Active && tracker.Observe([harness]).Length == 0, "Open Harness turn overrides previous step end");
            File.WriteAllText(file, "{");
            check(sources.DeepSeek().Single() == harness, "Incomplete Harness cache write preserves prior state");
            Harness(start + 1000, "null", "end", 3);
            Write(workDb, "UPDATE sessions SET status='completed',last_activity_at=1767225604000 WHERE id='w'");
            var finished = tracker.Observe([sources.WorkBuddy().Single(),sources.DeepSeek().Single()]);
            check(finished.Length == 2 && finished[1].State == Session.Ended, "WorkBuddy and Harness notify on new turns");
            Harness(start + 1000, "null", "end", 4);
            check(tracker.Observe([sources.WorkBuddy().Single(),sources.DeepSeek().Single()]).Length == 0,
                "Cache rewrite and repeated WorkBuddy completion are silent");
            Harness(start + 5000, "null", "abort", 6);
            Write(workDb, "UPDATE sessions SET status='failed',last_activity_at=1767225607000 WHERE id='w'");
            check(sources.DeepSeek().Single().State == Session.Stopped && sources.WorkBuddy().Single().State == Session.Failed &&
                tracker.Observe([sources.WorkBuddy().Single(), sources.DeepSeek().Single()]).Length == 0, "No completion for interrupted or failed rounds");

            // Cross-tool rename & title refresh checks: Codex (DB + session_index.jsonl), Antigravity, WorkBuddy, DeepSeek Harness
            Write(Path.Combine(root, "state_5.sqlite"), "UPDATE threads SET name='Codex新标题' WHERE id='c'");
            check(sources.Codex().Single().Title == "Codex新标题", "Codex picks up renamed thread title from SQLite");
            File.WriteAllText(Path.Combine(root, "session_index.jsonl"),
                """{"id":"c","thread_name":"Codex CLI重命名","updated_at":"2026-01-01T00:00:10Z"}""" + "\n");
            check(sources.Codex().Single().Title == "Codex CLI重命名", "Codex picks up newer renamed title from session_index.jsonl");
            Write(ag, "UPDATE conversation_summaries SET title='Antigravity新标题' WHERE conversation_id='a'");
            check(sources.Antigravity().Single().Title == "Antigravity新标题", "Antigravity picks up renamed title");
            Write(workDb, "UPDATE sessions SET custom_title='WorkBuddy新标题' WHERE id='w'");
            check(sources.WorkBuddy().Single().Title == "WorkBuddy新标题", "WorkBuddy picks up renamed custom_title");
            var renamedDsh = new { record = new { rows = new {
                turnBoundary = new { val = new { openTurnStartSeq = (int?)null, lastStepBoundary = new { kind = "abort" } } },
                sessionListMetadata = new { val = new { lastPromptAt = start + 5000 } },
                title = new { val = "DeepSeek新标题更长" }
            } } };
            var sameMtime = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(renamedDsh));
            File.SetLastWriteTimeUtc(file, sameMtime);
            check(sources.DeepSeek().Single().Title == "DeepSeek新标题更长", "DeepSeek Harness picks up renamed title even with same mtime via file length");
            using var monitor = new SessionMonitor(a => a(), true);
            int calls = 0;
            monitor.Alerted += batch => calls += batch.Length;
            monitor.Update(rows, [], alerts);
            monitor.MarkRead();
            monitor.Notify = false;
            monitor.Update(rows, [], [hosted]);
            check(calls == 3 && monitor.Unread == 1 && monitor.Alerts.Length == 4, "Mute preserves inbox and unread count");

            // Server-side activity filter ("chat" / "tools") prevents heavy tool-call bursts from burying dialogue!
            var sbSql = new System.Text.StringBuilder();
            sbSql.AppendLine("""INSERT INTO journal_items(session_id,epoch,ordinal,kind,lifecycle_state,hidden,payload_json) VALUES('o',1,100,'message','',0,'{"observedAt":1767225600001,"body":{"kind":"message","role":"user","blocks":[{"type":"text","text":"用户提问"}]}}');""");
            sbSql.AppendLine("""INSERT INTO journal_items(session_id,epoch,ordinal,kind,lifecycle_state,hidden,payload_json) VALUES('o',1,101,'message','',0,'{"observedAt":1767225600002,"body":{"kind":"message","role":"assistant","blocks":[{"type":"text","text":"助手回复"}]}}');""");
            sbSql.AppendLine("""INSERT INTO journal_items(session_id,epoch,ordinal,kind,lifecycle_state,hidden,payload_json) VALUES('o',1,102,'tool-call','running',0,'{"observedAt":1767225600003,"body":{"kind":"tool-call","name":"ask_question","input":{"questions":[{"question":"选哪一个？"}]}}}');""");
            sbSql.AppendLine("""INSERT INTO journal_items(session_id,epoch,ordinal,kind,lifecycle_state,hidden,payload_json) VALUES('o',1,103,'question','resolved',0,'{"itemId":"q-item-1","revision":2,"observedAt":1767225600004,"body":{"kind":"question","question":"选哪一个？","freeTextQuestionId":"q1","questions":[{"id":"q1","question":"选哪一个？","multiSelect":false,"options":[{"id":"o1","label":"(Recommended) 方案一 — 一步到位"},{"id":"o2","label":"方案二"}],"freeTextQuestionId":"q1"},{"id":"q2","question":"是否推送？","multiSelect":false,"options":[{"id":"o1","label":"推送"},{"id":"o2","label":"暂不"}]}],"resolution":{"state":"resolved","answers":[{"questionId":"q1","optionIds":["o1"]},{"questionId":"q2","optionIds":["o2"]}]}}}');""");
            for (int i = 0; i < 55; i++)
            {
                int ord = 104 + i;
                long ts = 1767225600100 + i;
                string payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    observedAt = ts,
                    body = new { kind = "tool-call", name = "run_command", input = new { CommandLine = $"echo {i}" } }
                }).Replace("'", "''");
                sbSql.AppendLine($"INSERT INTO journal_items(session_id,epoch,ordinal,kind,lifecycle_state,hidden,payload_json) VALUES('o',1,{ord},'tool-call','completed',0,'{payload}');");
            }
            for (int i = 0; i < 15; i++)
            {
                int ord = 200 + i;
                long ts = 1767225600200 + i;
                string payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    observedAt = ts,
                    body = new { kind = "message", role = "reasoning", blocks = new[] { new { type = "text", text = $"thinking {i}" } } }
                }).Replace("'", "''");
                sbSql.AppendLine($"INSERT INTO journal_items(session_id,epoch,ordinal,kind,lifecycle_state,hidden,payload_json) VALUES('o',1,{ord},'message','',0,'{payload}');");
            }
            Write(orca, sbSql.ToString());
            var orcaSess = sources.Orca().Single();
            var allSnap = SessionActivityReader.ReadSnapshot(orcaSess, sources, limit: 20, filter: "all");
            var chatSnap = SessionActivityReader.ReadSnapshot(orcaSess, sources, limit: 20, filter: "chat");
            var toolsSnap = SessionActivityReader.ReadSnapshot(orcaSess, sources, limit: 20, filter: "tools");
            check(allSnap.Items.Length == 20 && allSnap.Items.All(e => e.Kind == "command"),
                "Unfiltered tail of tool-heavy turn contains only latest commands");
            var chatTail = chatSnap.Items.TakeLast(3).ToArray();
            var parsedPrompt = chatTail[2].Prompt;
            check(chatSnap.Items.Length >= 3 &&
                chatSnap.Items.All(e => e.Kind is "user" or "message" or "question") &&
                chatSnap.Items.Count(e => e.Detail == "选哪一个？") == 1 &&
                chatTail[0].Kind == "user" && chatTail[0].Detail == "用户提问" &&
                chatTail[1].Kind == "message" && chatTail[1].Detail == "助手回复" &&
                chatTail[2].Kind == "question" &&
                parsedPrompt != null && parsedPrompt.Resolved && parsedPrompt.Questions.Length == 2 &&
                parsedPrompt.Questions[0].Options[0].Recommended &&
                parsedPrompt.Questions[0].Options[0].Label == "方案一" &&
                parsedPrompt.Questions[0].Options[0].Description == "一步到位" &&
                parsedPrompt.Questions[0].SelectedOptionIds.SequenceEqual(["o1"]) &&
                parsedPrompt.Questions[1].SelectedOptionIds.SequenceEqual(["o2"]),
                $"Server-side chat filter skips 55 tool calls, deduplicates ask_question, and parses multi-question prompt + resolution (got {chatSnap.Items.Length})");
            check(toolsSnap.Items.Length == 20 && toolsSnap.Items.All(e => e.Kind == "command"),
                "Server-side tools filter returns full page of command/tool entries");

            // Standalone Codex: request_user_input (resolved) + exec_approval_request (pending)
            var codexRollout = Path.Combine(root, "sessions", "c-standalone.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(codexRollout)!);
            string codexReqArgs = System.Text.Json.JsonSerializer.Serialize(new
            {
                questions = new[]
                {
                    new
                    {
                        id = "q1",
                        header = "部署策略",
                        question = "优先使用哪种策略？",
                        options = new[]
                        {
                            new { id = "o1", label = "(Recommended) 蓝绿发布 — 零停机" },
                            new { id = "o2", label = "滚动更新" }
                        }
                    }
                }
            });
            string codexOutJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                answers = new { q1 = new { answers = new[] { "蓝绿发布" } } }
            });
            File.WriteAllLines(codexRollout, [
                System.Text.Json.JsonSerializer.Serialize(new { timestamp = "2026-01-01T00:00:01Z", type = "response_item", payload = new { type = "function_call", name = "request_user_input", call_id = "call-1", arguments = codexReqArgs } }),
                System.Text.Json.JsonSerializer.Serialize(new { timestamp = "2026-01-01T00:00:02Z", type = "response_item", payload = new { type = "function_call_output", call_id = "call-1", output = codexOutJson } }),
                System.Text.Json.JsonSerializer.Serialize(new { timestamp = "2026-01-01T00:00:03Z", type = "event_msg", payload = new { type = "exec_approval_request", call_id = "ap-1", command = "dotnet build -c Release", reason = "需要验证编译" } })
            ]);
            Write(Path.Combine(root, "state_5.sqlite"), $"UPDATE threads SET rollout_path='{codexRollout.Replace("'", "''")}' WHERE id='c'");
            var codexSess = sources.Codex().Single();
            var codexSnap = SessionActivityReader.ReadSnapshot(codexSess, sources, limit: 20, filter: "chat");
            check(codexSnap.Items.Length == 2 &&
                codexSnap.Items[0].Prompt is { Resolved: true, PromptKind: "question" } cp0 &&
                cp0.Questions[0].Options[0].Recommended &&
                cp0.Questions[0].Options[0].Label == "蓝绿发布" &&
                cp0.Questions[0].SelectedOptionIds.SequenceEqual(["o1"]) &&
                codexSnap.Items[1].Status == "waiting" &&
                codexSnap.Items[1].Prompt is { Resolved: false, PromptKind: "approval" } cp1 &&
                cp1.Title == "执行终端命令？" &&
                cp1.Description.Contains("dotnet build -c Release") &&
                cp1.Questions[0].Options.Length == 3,
                $"Standalone Codex parses resolved request_user_input and pending exec_approval_request (got {codexSnap.Items.Length})");

            // Standalone Antigravity: double-encoded args.questions + GENERIC A1 answer + pending ask_question
            var agyLogDir = dir.CreateSubdirectory("antigravity/brain/a/.system_generated/logs").FullName;
            var agyTranscript = Path.Combine(agyLogDir, "transcript.jsonl");
            string agyQ1Json = System.Text.Json.JsonSerializer.Serialize(new[]
            {
                new
                {
                    is_multi_select = false,
                    question = "是否走代理？",
                    options = new[] { "(Recommended) 按供应商开关控制", "全部直连" }
                }
            });
            string agyQ2Json = System.Text.Json.JsonSerializer.Serialize(new[]
            {
                new
                {
                    is_multi_select = true,
                    question = "需要打包哪些端？",
                    options = new[] { "(Recommended) DeskHub", "MobileHub" }
                }
            });
            File.WriteAllLines(agyTranscript, [
                System.Text.Json.JsonSerializer.Serialize(new { step_index = 10, type = "PLANNER_RESPONSE", status = "DONE", created_at = "2026-01-01T00:00:01Z", tool_calls = new[] { new { name = "ask_question", args = new { questions = agyQ1Json } } } }),
                System.Text.Json.JsonSerializer.Serialize(new { step_index = 11, type = "GENERIC", status = "DONE", created_at = "2026-01-01T00:00:02Z", content = "Created At: 2026-01-01\nA1: (Recommended) 按供应商开关控制" }),
                System.Text.Json.JsonSerializer.Serialize(new { step_index = 12, type = "PLANNER_RESPONSE", status = "DONE", created_at = "2026-01-01T00:00:03Z", tool_calls = new[] { new { name = "ask_question", args = new { questions = agyQ2Json } } } })
            ]);
            var agySess = sources.Antigravity().Single();
            var agySnap = SessionActivityReader.ReadSnapshot(agySess, sources, limit: 20, filter: "chat");
            check(agySnap.Items.Length == 2 &&
                agySnap.Items[0].Prompt is { Resolved: true, PromptKind: "question" } ap0 &&
                ap0.Questions[0].Options[0].Recommended &&
                ap0.Questions[0].Options[0].Label == "按供应商开关控制" &&
                ap0.Questions[0].SelectedOptionIds.SequenceEqual(["o1"]) &&
                agySnap.Items[1].Status == "waiting" &&
                agySnap.Items[1].Prompt is { Resolved: false, PromptKind: "question" } ap1 &&
                ap1.Questions[0].MultiSelect &&
                ap1.Questions[0].Options.Length == 2,
                $"Standalone Antigravity parses double-encoded ask_question, GENERIC A1 resolution, and pending question (got {agySnap.Items.Length})");

            // Standalone WorkBuddy: pending ask_user_question tool_use
            var wbProjDir = dir.CreateSubdirectory(".workbuddy/projects/demo").FullName;
            File.WriteAllLines(Path.Combine(wbProjDir, "w.jsonl"), [
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "message",
                    role = "assistant",
                    timestamp = 1767225605000L,
                    content = new[]
                    {
                        new
                        {
                            type = "tool_use",
                            id = "tu-1",
                            name = "ask_user_question",
                            input = new
                            {
                                questions = new[]
                                {
                                    new
                                    {
                                        id = "q1",
                                        question = "确认清理缓存吗？",
                                        options = new[] { new { id = "yes", label = "(Recommended) 立即清理" }, new { id = "no", label = "稍后" } }
                                    }
                                }
                            }
                        }
                    }
                })
            ]);
            var wbSess = sources.WorkBuddy().Single();
            var wbSnap = SessionActivityReader.ReadSnapshot(wbSess, sources, limit: 20, filter: "chat");
            check(wbSnap.Items.Length == 1 &&
                wbSnap.Items[0].Status == "waiting" &&
                wbSnap.Items[0].Prompt is { Resolved: false, PromptKind: "question" } wp &&
                wp.Questions[0].Options[0].Recommended &&
                wp.Questions[0].Options[0].Label == "立即清理",
                $"Standalone WorkBuddy parses pending ask_user_question (got {wbSnap.Items.Length})");

            // Standalone DeepSeek Harness: active userQuestions in projcache
            var dshActiveRecord = new
            {
                record = new
                {
                    rows = new
                    {
                        turnBoundary = new { val = new { openTurnStartSeq = 42, lastStepBoundary = new { kind = "end" } } },
                        sessionListMetadata = new { val = new { lastPromptAt = start + 6000 } },
                        title = new { val = "DeepSeek待确认" },
                        userQuestions = new
                        {
                            val = new
                            {
                                questions = new
                                {
                                    active = new[]
                                    {
                                        new
                                        {
                                            id = "dq1",
                                            question = "选择输出格式？",
                                            options = new[] { "(Recommended) Markdown", "JSON" }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            };
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(dshActiveRecord));
            File.SetLastWriteTimeUtc(file, DateTimeOffset.FromUnixTimeMilliseconds(start + 12000).UtcDateTime);
            var dshSess = sources.DeepSeek().Single();
            var dshSnap = SessionActivityReader.ReadSnapshot(dshSess, sources, limit: 20, filter: "chat");
            check(dshSess.State == Session.Waiting &&
                dshSnap.Items.Length == 1 &&
                dshSnap.Items[0].Status == "waiting" &&
                dshSnap.Items[0].Prompt is { Resolved: false, PromptKind: "question" } dp &&
                dp.Questions[0].Options[0].Recommended &&
                dp.Questions[0].Options[0].Label == "Markdown",
                $"Standalone DeepSeek Harness parses active userQuestions into structured prompt (got {dshSnap.Items.Length})");

            // Large Codex rollout with >3.5 MB of tool output between older and newer chat messages
            // must automatically widen its read window on filter='chat' so older dialogue still appears in one fetch.
            var bigCodexLines = new List<string>
            {
                System.Text.Json.JsonSerializer.Serialize(new { timestamp = "2026-01-01T00:00:01Z", type = "response_item", payload = new { type = "message", role = "user", content = "更早的用户问题" } }),
                System.Text.Json.JsonSerializer.Serialize(new { timestamp = "2026-01-01T00:00:02Z", type = "response_item", payload = new { type = "message", role = "assistant", content = "更早的助手回复" } })
            };
            string bigChunk = new string('x', 80 * 1024);
            for (int k = 0; k < 48; k++)
            {
                bigCodexLines.Add(System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = $"2026-01-01T00:01:{k:00}Z",
                    type = "response_item",
                    payload = new { type = "function_call_output", call_id = $"big-{k}", output = bigChunk }
                }));
            }
            bigCodexLines.Add(System.Text.Json.JsonSerializer.Serialize(new { timestamp = "2026-01-01T00:02:01Z", type = "response_item", payload = new { type = "message", role = "assistant", content = "最新回复1" } }));
            bigCodexLines.Add(System.Text.Json.JsonSerializer.Serialize(new { timestamp = "2026-01-01T00:02:02Z", type = "response_item", payload = new { type = "message", role = "assistant", content = "最新回复2" } }));
            File.WriteAllLines(codexRollout, bigCodexLines);
            var bigChatSnap = SessionActivityReader.ReadSnapshot(codexSess, sources, limit: 45, filter: "chat");
            check(bigChatSnap.Items.Length == 4 &&
                bigChatSnap.Items[0].Detail == "更早的用户问题" &&
                bigChatSnap.Items[3].Detail == "最新回复2",
                $"Codex chat filter auto-widens past >3.8 MB of tool outputs to load earlier dialogue in one fetch (got {bigChatSnap.Items.Length})");

            // Queued follow-up messages across Orca, Codex, DeepSeek Harness, Antigravity, WorkBuddy + pending tracker
            // 1) Orca journal_queue_cards (waiting + steer + returned; ignores dispatched & withdrawn)
            Write(orca, """
                CREATE TABLE journal_queue_cards(session_id,epoch,message_id,revision,state,position REAL,command_turn_item_id,payload_json,item_owner_json);
                INSERT INTO journal_queue_cards VALUES
                  ('o',1,'1798283785001-a',1,'waiting',1.0,NULL,'{"body":{"kind":"message","role":"user","blocks":[{"type":"text","text":"排队消息一"},{"type":"image-ref","path":"C:/tmp/a.png"}]},"deliveryMode":"queue","targetSelection":{"agent":"codex"},"holdReason":null,"returnedReason":null}',NULL),
                  ('o',1,'1798283785002-b',1,'waiting',2.0,NULL,'{"body":{"kind":"message","role":"user","blocks":[{"type":"text","text":"插队消息二"}]},"deliveryMode":"steer","targetSelection":{"agent":"claude"}}',NULL),
                  ('o',1,'1798283785003-c',1,'returned',3.0,NULL,'{"body":{"kind":"message","role":"user","blocks":[{"type":"text","text":"发送失败消息"}]},"returnedReason":"Another window holds this session"}',NULL),
                  ('o',1,'1798283785004-d',2,'dispatched',4.0,NULL,'{"body":{"kind":"message","role":"user","blocks":[{"type":"text","text":"已发出不应显示"}]}}',NULL),
                  ('o',1,'1798283785005-e',2,'withdrawn',5.0,NULL,'{"body":{"kind":"message","role":"user","blocks":[{"type":"text","text":"已撤回不应显示"}]}}',NULL);
                """);
            var orcaQueuedSnap = SessionActivityReader.ReadSnapshot(hosted, sources, limit: 20, filter: "chat");
            check(orcaQueuedSnap.Queued is { Length: 3 } &&
                orcaQueuedSnap.Queued[0] is { Text: "排队消息一", State: "waiting", Mode: "queue", ImageCount: 1, Timestamp: 1798283785001, TargetAgent: "" } &&
                orcaQueuedSnap.Queued[1] is { Text: "插队消息二", State: "waiting", Mode: "steer", TargetAgent: "claude" } &&
                orcaQueuedSnap.Queued[2] is { Text: "发送失败消息", State: "returned", Reason: "Another window holds this session" },
                $"Orca reads waiting/steer/returned cards from journal_queue_cards (got {orcaQueuedSnap.Queued?.Length ?? 0})");

            // 2) Standalone Codex queue_1.sqlite queued_items (including desktop wrapper header cleanup)
            var codexQueueDb = Path.Combine(root, "queue_1.sqlite");
            Write(codexQueueDb, """
                CREATE TABLE queued_items(id TEXT PRIMARY KEY,thread_id TEXT,payload_json TEXT,queue_order INTEGER,created_at_ms INTEGER,updated_at_ms INTEGER);
                INSERT INTO queued_items VALUES
                  ('q-c1','c','{"UserInput":{"content":[{"type":"text","text":"\n# Files mentioned by the user:\n\n## shot.png: C:/tmp/shot.png\nImage attachment: true\n\n## My request:\n修一下排队展示"}]}}',1,1798283786000,1798283786000),
                  ('q-c2','c','{"Steer":{"content":[{"type":"text","text":"先跑单测"}]}}',2,1798283787000,1798283787000),
                  ('q-other','other-thread','{"UserInput":{"content":[{"type":"text","text":"别的线程"}]}}',1,1798283788000,1798283788000);
                """);
            var codexQueuedSnap = SessionActivityReader.ReadSnapshot(codexSess, sources, limit: 20, filter: "chat");
            check(codexQueuedSnap.Queued is { Length: 2 } &&
                codexQueuedSnap.Queued[0] is { Id: "q-c1", Text: "修一下排队展示", State: "waiting", Mode: "queue", ImageCount: 1 } &&
                codexQueuedSnap.Queued[1] is { Id: "q-c2", Text: "先跑单测", Mode: "steer" },
                $"Codex reads queued_items from queue_1.sqlite with wrapper cleanup (got {codexQueuedSnap.Queued?.Length ?? 0})");

            // 3) DeepSeek Harness inbox next-step & next-turn
            var dshQueuedRecord = new
            {
                record = new
                {
                    rows = new
                    {
                        turnBoundary = new { val = new { openTurnStartSeq = 42, lastStepBoundary = new { kind = "start" } } },
                        sessionListMetadata = new { val = new { lastPromptAt = start + 6000 } },
                        title = new { val = "DeepSeek排队测试" },
                        inbox = new
                        {
                            val = new Dictionary<string, object>
                            {
                                ["next-step"] = new object[] { new { id = "ns1", text = "下一步先检查日志", timestamp = 1798283789000L } },
                                ["next-turn"] = new object[] { new { id = "nt1", content = new object[] { new { type = "text", text = "下一轮补充文档" }, new { type = "image" } } } }
                            }
                        }
                    }
                }
            };
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(dshQueuedRecord));
            var dshQueuedSnap = SessionActivityReader.ReadSnapshot(dshSess, sources, limit: 20, filter: "chat");
            check(dshQueuedSnap.Queued is { Length: 2 } &&
                dshQueuedSnap.Queued[0] is { Id: "ns1", Text: "下一步先检查日志", Mode: "steer" } &&
                dshQueuedSnap.Queued[1] is { Id: "nt1", Text: "下一轮补充文档", Mode: "queue", ImageCount: 1 },
                $"DeepSeek Harness reads inbox next-step and next-turn queued items (got {dshQueuedSnap.Queued?.Length ?? 0})");

            // 4) Antigravity pending USER_INPUT (not duplicated into Items) + DeskHub pending reply tracker
            var agyTranscriptPath = Path.Combine(root, "antigravity", "brain", "a", ".system_generated", "logs", "transcript.jsonl");
            File.AppendAllText(agyTranscriptPath, "\n" + System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "USER_INPUT",
                status = "QUEUED",
                created_at = "2026-01-01T00:00:09Z",
                content = "<USER_REQUEST>\nAGY队列里的跟进\n</USER_REQUEST>"
            }) + "\n");
            SessionActivityReader.ClearPendingRepliesForTest();
            string pendingAgyId = SessionActivityReader.TrackPendingReply("antigravity/a", "通过CLI刚发出的跟进", steerNow: false, processBacked: true);
            var agyQueuedSess = sources.Antigravity().Single();
            var agyQueuedSnap = SessionActivityReader.ReadSnapshot(agyQueuedSess, sources, limit: 20, filter: "chat");
            check(agyQueuedSnap.Queued is { Length: 2 } &&
                agyQueuedSnap.Queued[0].Text == "AGY队列里的跟进" &&
                agyQueuedSnap.Queued[1] is { Text: "通过CLI刚发出的跟进", State: "waiting" } &&
                !agyQueuedSnap.Items.Any(it => it.Detail.Contains("AGY队列里的跟进", StringComparison.Ordinal)),
                $"Antigravity extracts queued USER_INPUT + DeskHub tracked pending reply without duplicating in Items (got {agyQueuedSnap.Queued?.Length ?? 0})");
            SessionActivityReader.CompletePendingReply(pendingAgyId, ok: false, errorReason: "CLI exit 1");
            var agyFailedSnap = SessionActivityReader.ReadSnapshot(agyQueuedSess, sources, limit: 20, filter: "chat");
            check(agyFailedSnap.Queued is { Length: 2 } &&
                agyFailedSnap.Queued[1] is { State: "returned", Reason: "CLI exit 1" },
                "Antigravity failed pending reply transitions to returned state with error reason");
            SessionActivityReader.ClearPendingRepliesForTest();

            // 5) WorkBuddy queued user message (routed to Queued, not Items)
            var wbTranscriptPath = Path.Combine(wbProjDir, "w.jsonl");
            File.AppendAllText(wbTranscriptPath, "\n" + System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "message",
                role = "user",
                status = "queued",
                timestamp = 1798283790000L,
                content = new object[] { new { type = "text", text = "WorkBuddy排队指令" } }
            }) + "\n");
            var wbQueuedSnap = SessionActivityReader.ReadSnapshot(wbSess, sources, limit: 20, filter: "chat");
            check(wbQueuedSnap.Queued is { Length: 1 } &&
                wbQueuedSnap.Queued[0].Text == "WorkBuddy排队指令" &&
                !wbQueuedSnap.Items.Any(it => it.Detail.Contains("WorkBuddy排队指令", StringComparison.Ordinal)),
                $"WorkBuddy extracts queued user messages without duplicating in Items (got {wbQueuedSnap.Queued?.Length ?? 0})");

            // 6) DeskHub managed SessionFollowUpQueue: enqueue, edit (preserving attachments), reorder, delete,
            //    send_now (Orca steerNow=true when running), send_all batch merge, auto-dispatch on turn end, pause on abort
            var mq = new SessionFollowUpQueue();
            var runningOrca = hosted with { State = Session.Running, Turn = "t1" };
            var mq1 = mq.Enqueue(runningOrca.Key, "@C:\\tmp\\shot.png\n你看看");
            var mq2 = mq.Enqueue(runningOrca.Key, "你重新通过互传发送给我");
            var mq3 = mq.Enqueue(runningOrca.Key, "第三条测试");
            check(mq.GetItems(runningOrca.Key) is { Length: 3 } initMq &&
                initMq[0] is { Text: "你看看", ImageCount: 1, Managed: true } &&
                initMq[1].Text == "你重新通过互传发送给我",
                "Managed queue enqueues multiple follow-ups with Managed=true and attachment count");

            var editRes = mq.Edit(runningOrca.Key, mq1.Id, "你看看这张截图");
            check(editRes.Ok && mq.GetItems(runningOrca.Key)[0] is { Text: "你看看这张截图", ImageCount: 1 },
                "Managed queue edit updates text while preserving leading attachment prefix");

            var reorderRes = mq.Reorder(runningOrca.Key, [mq2.Id, mq1.Id, mq3.Id]);
            check(reorderRes.Ok && mq.GetItems(runningOrca.Key).Select(x => x.Id).SequenceEqual([mq2.Id, mq1.Id, mq3.Id]),
                "Managed queue reorder updates execution order cleanly");

            var delRes = mq.Delete(runningOrca.Key, mq3.Id);
            check(delRes.Ok && mq.GetItems(runningOrca.Key).Length == 2,
                "Managed queue delete removes targeted item cleanly");

            var dispatchedLog = new List<(string Text, bool Steer)>();
            var sendOneRes = mq.SendItemNowAsync(runningOrca, mq2.Id, (_, txt, steer, _) =>
            {
                dispatchedLog.Add((txt, steer));
                return Task.FromResult((true, "ok"));
            }, CancellationToken.None).GetAwaiter().GetResult();
            check(sendOneRes.Ok && dispatchedLog.Count == 1 &&
                dispatchedLog[0] == ("你重新通过互传发送给我", true) &&
                mq.GetItems(runningOrca.Key).Length == 1,
                "Managed queue SendItemNow dispatches immediately with steerNow=true on running Orca");

            var mq4 = mq.Enqueue(runningOrca.Key, "顺便提交代码");
            var sendAllRes = mq.SendAllNowAsync(runningOrca, (_, txt, steer, _) =>
            {
                dispatchedLog.Add((txt, steer));
                return Task.FromResult((true, "ok"));
            }, CancellationToken.None).GetAwaiter().GetResult();
            check(sendAllRes.Ok && dispatchedLog.Count == 2 &&
                dispatchedLog[1].Text.Contains("你看看这张截图", StringComparison.Ordinal) &&
                dispatchedLog[1].Text.Contains("顺便提交代码", StringComparison.Ordinal) &&
                dispatchedLog[1].Steer &&
                mq.GetItems(runningOrca.Key).Length == 0,
                "Managed queue SendAllNow merges all waiting messages and clears queue");

            // Auto-dispatch holds while Running or Waiting, pauses on Stopped, and dispatches head on Done
            mq.Enqueue(runningOrca.Key, "自动续发测试");
            var autoDispatched = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            SessionQueueDispatchAsync autoFn = (_, txt, _, _) =>
            {
                autoDispatched.TrySetResult(txt);
                return Task.FromResult((true, "ok"));
            };
            mq.ObserveSessions([runningOrca], autoFn, CancellationToken.None);
            mq.ObserveSessions([runningOrca with { State = Session.Waiting }], autoFn, CancellationToken.None);
            check(!autoDispatched.Task.IsCompleted, "Managed queue never auto-dispatches while Running or Waiting");
            mq.ObserveSessions([runningOrca with { State = Session.Stopped }], autoFn, CancellationToken.None);
            check(mq.GetItems(runningOrca.Key)[0].State == "paused" && !autoDispatched.Task.IsCompleted,
                "Managed queue pauses automatically when session stops/aborts");
            mq.Resume(runningOrca.Key);
            mq.ObserveSessions([runningOrca with { State = Session.Ended, Turn = "t2" }], autoFn, CancellationToken.None);
            check(autoDispatched.Task.Wait(TimeSpan.FromSeconds(2)) && autoDispatched.Task.Result == "自动续发测试",
                "Managed queue auto-dispatches head item once resumed and session settles");

            // Multi-item queue must keep Q2 & Q3 intact after Q1 dispatches, never prematurely dumping on stale Complete ticks,
            // and migrate cleanly when a fresh Orca session resolves from orca/<nativeId> to codex/<threadId>.
            var multiQ = new SessionFollowUpQueue();
            string initialKey = "orca/" + hosted.NativeId;
            var freshOrca = hosted with { Key = initialKey, State = Session.Running, Turn = "t10" };
            var multi1 = multiQ.Enqueue(freshOrca.Key, "第一条排队", freshOrca.NativeId);
            var multi2 = multiQ.Enqueue(freshOrca.Key, "第二条排队", freshOrca.NativeId);
            var multi3 = multiQ.Enqueue(freshOrca.Key, "第三条排队", freshOrca.NativeId);
            var multiLog = new List<string>();
            SessionQueueDispatchAsync multiFn = (_, txt, _, _) =>
            {
                lock (multiLog) multiLog.Add(txt);
                return Task.FromResult((true, "ok"));
            };
            // Session binds to codex/<threadId> and completes Turn 10 -> only Q1 dispatches, Q2 & Q3 stay managed & editable!
            var boundSettled = hosted with { State = Session.Complete, Turn = "t10", Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            multiQ.ObserveSessions([boundSettled], multiFn, CancellationToken.None);
            SpinWait.SpinUntil(() => { lock (multiLog) return multiLog.Count >= 1; }, 2000);
            // Simulate subsequent ticks while Q1 has just been accepted (State hasn't flipped to Running yet, Turn flickers):
            multiQ.ObserveSessions([boundSettled with { Turn = "t11" }], multiFn, CancellationToken.None);
            Thread.Sleep(80);
            check(multiLog.Count == 1 && multiLog[0] == "第一条排队" &&
                multiQ.GetItems(hosted.Key, hosted.NativeId) is { Length: 2 } afterFirst &&
                afterFirst[0].Id == multi2.Id && afterFirst[1].Id == multi3.Id,
                "Multi-item queue preserves Q2 & Q3 after Q1 dispatches and migrates across orca->codex key change");
            check(multiQ.Edit(hosted.Key, multi2.Id, "第二条已编辑", hosted.NativeId).Ok &&
                multiQ.Delete(hosted.Key, multi3.Id, hosted.NativeId).Ok &&
                multiQ.GetItems(hosted.Key, hosted.NativeId) is { Length: 1 } editedRest &&
                editedRest[0].Text == "第二条已编辑",
                "Remaining items stay editable and cancellable after key migration and first dispatch");
            // Once Q1 actually runs and completes, Q2 dispatches next (after brief 1.2s settle guard).
            multiQ.ObserveSessions([boundSettled with { State = Session.Running, Turn = "t11" }], multiFn, CancellationToken.None);
            Thread.Sleep(1250);
            multiQ.ObserveSessions([boundSettled with { State = Session.Complete, Turn = "t11" }], multiFn, CancellationToken.None);
            SpinWait.SpinUntil(() => { lock (multiLog) return multiLog.Count >= 2; }, 2000);
            check(multiLog.Count == 2 && multiLog[1] == "第二条已编辑" &&
                multiQ.GetItems(hosted.Key, hosted.NativeId).Length == 0,
                "Q2 dispatches cleanly once Q1 finishes running");
            // Same-provider targetSelection in Orca native queue must not emit bogus '切换至 Codex'
            var sameAgentSnap = SessionActivityReader.ReadSnapshot(hosted, sources, limit: 10, filter: "chat");
            check(sameAgentSnap.Queued == null || sameAgentSnap.Queued.All(q => !string.Equals(q.TargetAgent, "codex", StringComparison.OrdinalIgnoreCase)),
                "Native Orca queue suppresses same-provider targetAgent label");

            // Filenames containing parentheses like scaled_1000019886(1).jpg must encode cleanly & strip cleanly in queue preview
            string parenRef = SessionVisuals.FormatAttachmentReference(isOrca: true, @"C:\Users\DemoUser\Downloads\DeskHub\ai-attachments\scaled_1000019886(1).jpg");
            check(parenRef.Contains("%281%29.jpg", StringComparison.Ordinal) &&
                SessionActivityReader.CleanQueuedDisplayText(
                    "![scaled_1000019886(1).jpg](file:///C:/Users/DemoUser/Downloads/DeskHub/ai-attachments/scaled_1000019886(1).jpg)\n看看这张图",
                    out int parenImgs) == "看看这张图" && parenImgs == 1,
                "Attachment formatting encodes parentheses and queue text cleaner strips parenthesized image links");

            // 7) Slash commands, skills, Orca bots, and workspace @ file completions
            var fakeWs = dir.CreateSubdirectory("demo-repo").FullName;
            File.WriteAllText(Path.Combine(fakeWs, "AGENTS.md"), "# rules");
            File.WriteAllText(Path.Combine(fakeWs, ".gitignore"), "bin/\n");
            var srcSub = Directory.CreateDirectory(Path.Combine(fakeWs, "src")).FullName;
            File.WriteAllText(Path.Combine(srcSub, "AppService.cs"), "class AppService {}");
            var skillDir = dir.CreateSubdirectory(".agents/skills/my-demo-skill").FullName;
            File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), "---\nname: my-demo-skill\ndescription: 自动化部署演示技能\n---\n");
            var botDir = dir.CreateSubdirectory(".orca/bots/git-helper").FullName;
            File.WriteAllText(Path.Combine(botDir, "bot.json"), """{"id":"b1","name":"Git 管家","agent":"codex"}""");
            File.WriteAllText(Path.Combine(botDir, "SOUL.md"), "# Git 管家\n专门处理 Git 变基与推送。");
            string wsRecJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                provider = "antigravity",
                conversationName = "Code",
                location = new { workspacePath = fakeWs }
            }).Replace("'", "''");
            Write(orca, $"UPDATE agent_session_records SET record_json='{wsRecJson}' WHERE session_id='o';");
            var slashRes = SessionCompletion.Query(hosted, sources, "slash", "");
            check(slashRes.Items.Any(i => i.Kind == "command" && i.Label == "/fork") &&
                slashRes.Items.Any(i => i.Kind == "skill" && i.Label == "/my-demo-skill" && i.Description.Contains("自动化部署")),
                $"Orca slash completions return built-in commands and discovered skills (got {slashRes.Items.Length})");
            var codexSkillRes = SessionCompletion.Query(codexSess, sources, "skill", "demo");
            check(codexSkillRes.Items.Length == 1 && codexSkillRes.Items[0].InsertText == "$my-demo-skill ",
                "Codex $ skill completions filter by query and insert $skill token");
            var mentionRes = SessionCompletion.Query(hosted, sources, "mention", "");
            check(mentionRes.Items.Any(i => i.Kind == "bot" && i.Label == "Git 管家" && i.Badge == "聊天") &&
                mentionRes.Items.Any(i => i.Kind == "file" && i.Label == "AGENTS.md" && i.InsertText == "@AGENTS.md "),
                $"Orca @ mention completions list bots and workspace root files (got {mentionRes.Items.Length})");
            var fileFilterRes = SessionCompletion.Query(hosted, sources, "mention", "AppServ");
            check(fileFilterRes.Items.Any(i => i.Kind == "file" && i.InsertText == "@src/AppService.cs " && i.Description == "src"),
                "Workspace @ file search matches nested files with relative path");

            // 8) Codex <heartbeat> automation XML formatting (NOTIFY, DONT_NOTIFY, prose+XML, and automation_run output)
            var (hbNotifyTitle, hbNotifyDetail) = SessionActivityReader.FormatCodexAssistantMessage(
                "<heartbeat>\n  <automation_id>079e1a83-80df-4a40-a416-55e0b809715e</automation_id>\n  <decision>NOTIFY</decision>\n  <message>21:17 巡检正常 &amp; 可用内存 11.64 GB。</message>\n</heartbeat>");
            check(hbNotifyTitle == "AI 回复 · 定时巡检" &&
                hbNotifyDetail == "21:17 巡检正常 & 可用内存 11.64 GB。" &&
                !hbNotifyDetail.Contains("<heartbeat>", StringComparison.Ordinal),
                "Codex NOTIFY heartbeat strips XML wrapper, unescapes entities, and labels 定时巡检");

            var (hbQuietTitle, hbQuietDetail) = SessionActivityReader.FormatCodexAssistantMessage(
                "<heartbeat>\n<automation_id>id-2</automation_id>\n<decision>DONT_NOTIFY</decision>\n<message>状态稳定，无需打扰。</message>\n</heartbeat>");
            check(hbQuietTitle == "AI 回复 · 静默巡检" && hbQuietDetail == "状态稳定，无需打扰。",
                "Codex DONT_NOTIFY heartbeat labels 静默巡检 and extracts quiet message");

            var (hbProseTitle, hbProseDetail) = SessionActivityReader.FormatCodexAssistantMessage(
                "检测到内存接近上限。\n\n<heartbeat>\n<automation_id>id-3</automation_id>\n<decision>NOTIFY</decision>\n<message>建议关闭闲置进程。</message>\n</heartbeat>");
            check(hbProseTitle == "AI 回复 · 定时巡检" &&
                hbProseDetail == "检测到内存接近上限。\n\n建议关闭闲置进程。",
                "Codex heartbeat preserves non-duplicate leading prose alongside extracted message");

            File.AppendAllLines(codexRollout, [
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = "2026-01-01T00:00:05Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "message",
                        role = "assistant",
                        content = new[]
                        {
                            new
                            {
                                type = "output_text",
                                text = "<heartbeat>\n  <automation_id>a1</automation_id>\n  <decision>NOTIFY</decision>\n  <message>巡检一切正常。</message>\n</heartbeat>"
                            }
                        }
                    }
                })
            ]);
            var hbRolloutSnap = SessionActivityReader.ReadSnapshot(codexSess, sources, limit: 20, filter: "chat");
            check(hbRolloutSnap.Items.Any(e => e.Kind == "message" && e.Title == "AI 回复 · 定时巡检" && e.Detail == "巡检一切正常。"),
                "ReadCodexEntries formats <heartbeat> assistant messages cleanly in chat view");

            // 9) Pure in-memory Codex rollout image recovery for deleted temporary ImageView PNGs (zero disk writes)
            CodexRolloutImageRecovery.ClearCacheForTest();
            byte[] fakePng1 = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
            byte[] fakePng2 = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 5, 6, 7, 8, 9];
            string deletedPath1 = Path.Combine(root, ".work", "dialog-audit", "1080-merge.png");
            string deletedPath2 = Path.Combine(root, ".work", "dialog-audit", "1080-tag (1).png");
            string fileUri1 = "file:///" + deletedPath1.Replace('\\', '/');
            string fileUri2 = "file:///" + deletedPath2.Replace('\\', '/').Replace(" ", "%20").Replace("(", "%28").Replace(")", "%29");
            File.AppendAllLines(codexRollout, [
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = "2026-01-01T00:00:06Z",
                    type = "event_msg",
                    payload = new { type = "item_completed", item = new { type = "ImageView", id = "exec-img-1", path = fileUri1 } }
                }),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = "2026-01-01T00:00:06Z",
                    type = "event_msg",
                    payload = new { type = "item_completed", item = new { type = "ImageView", id = "exec-img-2", path = fileUri2 } }
                }),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = "2026-01-01T00:00:06Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "custom_tool_call_output",
                        call_id = "call-img-batch",
                        output = new object[]
                        {
                            new { type = "input_text", text = "Script completed" },
                            new { type = "input_image", image_url = "data:image/png;base64," + Convert.ToBase64String(fakePng1) },
                            new { type = "input_image", image_url = "data:image/png;base64," + Convert.ToBase64String(fakePng2) }
                        }
                    }
                })
            ]);
            var rec1 = CodexRolloutImageRecovery.TryReadImageBytes(deletedPath1, codexRollout);
            var rec2 = CodexRolloutImageRecovery.TryReadImageBytes(deletedPath2, codexRollout);
            var recMiss = CodexRolloutImageRecovery.TryReadImageBytes(Path.Combine(root, ".work", "no-such.png"), codexRollout);
            check(rec1 != null && rec1.SequenceEqual(fakePng1) &&
                rec2 != null && rec2.SequenceEqual(fakePng2) &&
                recMiss == null &&
                !File.Exists(deletedPath1) && !File.Exists(deletedPath2),
                "CodexRolloutImageRecovery recovers deleted batched ImageView PNGs in memory with zero disk writes");
            CodexRolloutImageRecovery.ClearCacheForTest();
            CodexRolloutImageRecovery.RememberRolloutHints(codexRollout, [
                new SessionActivityEntry("message", "AI 回复", $"@{deletedPath1}\nViewed image", "", "done", 1000)
            ]);
            var recViaHint = CodexRolloutImageRecovery.TryReadImageBytes(deletedPath1, null);
            check(recViaHint != null && recViaHint.SequenceEqual(fakePng1),
                "CodexRolloutImageRecovery resolves remembered rollout hint without explicit sessionKey");
            CodexRolloutImageRecovery.ClearCacheForTest();

            // 10) Codex request_user_input_async + <send_user_message_question_reply> end-to-end lifecycle
            var asyncRollout = Path.Combine(sessions, "codex-async-q.jsonl");
            var asyncKey = "codex/async-thread-1";
            Write(Path.Combine(root, "state_5.sqlite"), $$"""
                INSERT INTO threads VALUES ('async-thread-1','{{asyncRollout.Replace("'", "''")}}','Async Q','{{root.Replace("'", "''")}}',2000,0,'user','Codex Desktop','cli');
                """);
            string asyncArgs = System.Text.Json.JsonSerializer.Serialize(new
            {
                questions = new object[]
                {
                    new { title = "方便的话，告诉我小米手机型号和车机图标。不确定的项可以先跳过。" },
                    new
                    {
                        title = "你现在手头有没有可用于做盒子的设备？",
                        options = new[] { "先用 Windows 电脑和小米手机验证", "有树莓派或其他 Linux 开发板" }
                    }
                }
            });
            File.WriteAllLines(asyncRollout, [
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = "2027-01-02T03:02:00Z",
                    type = "event_msg",
                    payload = new { type = "task_started", turn_id = "t-async-1" }
                }),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = "2027-01-02T03:02:14Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "function_call",
                        name = "request_user_input_async",
                        call_id = "call_async_1",
                        status = "completed",
                        arguments = asyncArgs
                    }
                }),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = "2027-01-02T03:02:15Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "function_call_output",
                        call_id = "call_async_1",
                        output = "{\"accepted\":true}"
                    }
                }),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = "2027-01-02T03:02:21Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "custom_tool_call",
                        name = "exec",
                        call_id = "call_exec_after",
                        status = "completed",
                        input = "web search while waiting"
                    }
                }),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = "2027-01-02T03:02:22Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "message",
                        role = "assistant",
                        content = new[] { new { type = "output_text", text = "我先查一下开源项目，你随时可以补充回答。" } }
                    }
                })
            ]);
            var asyncTail = new CodexTail();
            var asyncTailPending = asyncTail.Read(asyncRollout, asyncKey, "Async Q", new byte[1024]);
            check(asyncTailPending.State == Session.Running && asyncTailPending.Questions == 2,
                "CodexTail keeps Running state and tracks pending request_user_input_async question count");
            var asyncSess = new Session("Codex", asyncKey, "Async Q", Session.Running, 2000, "t-async-1");
            var asyncPendingSnap = SessionActivityReader.ReadSnapshot(asyncSess, sources, limit: 20, filter: "chat");
            var pendingAsyncCard = asyncPendingSnap.Items.FirstOrDefault(e => e.Kind == "question" && e.Prompt != null);
            check(pendingAsyncCard != null &&
                pendingAsyncCard.Status == "waiting" &&
                pendingAsyncCard.Prompt!.Resolved == false &&
                pendingAsyncCard.Prompt.ItemId == "codex-asyncq-call_async_1" &&
                pendingAsyncCard.Prompt.Questions.Length == 2 &&
                pendingAsyncCard.Prompt.Questions[0].Options.Length == 0 &&
                pendingAsyncCard.Prompt.Questions[0].AllowOther &&
                pendingAsyncCard.Prompt.Questions[1].Options.Length == 2,
                "Pending request_user_input_async stays unresolved while {\"accepted\":true} and later tools run");

            // Now append <send_user_message_question_reply> skipping Q0 and answering ONLY Q1 (index 1)!
            string skipReplyJson = System.Text.Json.JsonSerializer.Serialize(new[]
            {
                new
                {
                    questionItemId = "[\"request_user_input_async\",\"call_async_1\",1]",
                    question = "你现在手头有没有可用于做盒子的设备？",
                    answer = "先用 Windows 电脑和小米手机验证"
                }
            });
            File.AppendAllLines(asyncRollout, [
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp = "2027-01-02T03:03:25Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "message",
                        role = "user",
                        content = new[] { new { type = "input_text", text = $"<send_user_message_question_reply>\n{skipReplyJson}\n</send_user_message_question_reply>\n" } }
                    }
                })
            ]);
            var asyncTailAnswered = asyncTail.Read(asyncRollout, asyncKey, "Async Q", new byte[1024]);
            check(asyncTailAnswered.Questions == 0,
                "CodexTail clears pending async question count after <send_user_message_question_reply>");
            var asyncResolvedSnap = SessionActivityReader.ReadSnapshot(asyncSess, sources, limit: 20, filter: "chat");
            var resolvedAsyncCard = asyncResolvedSnap.Items.FirstOrDefault(e => e.Kind == "question" && e.Prompt?.ItemId == "codex-asyncq-call_async_1");
            check(resolvedAsyncCard != null &&
                resolvedAsyncCard.Status == "done" &&
                resolvedAsyncCard.Prompt!.Resolved &&
                string.IsNullOrEmpty(resolvedAsyncCard.Prompt.Questions[0].SelectedOther) &&
                resolvedAsyncCard.Prompt.Questions[0].SelectedOptionIds.Length == 0 &&
                resolvedAsyncCard.Prompt.Questions[1].SelectedOptionIds.SequenceEqual(["o1"]) &&
                asyncResolvedSnap.Items.All(e => !e.Detail.Contains("<send_user_message_question_reply>", StringComparison.OrdinalIgnoreCase)),
                "Codex <send_user_message_question_reply> resolves exact question index even when Q0 is skipped and suppresses raw XML bubble");

            // When limit=1 truncates the original function_call, the reply must still render as a clean resolved prompt card (never raw XML)
            var asyncTruncSnap = SessionActivityReader.ReadSnapshot(asyncSess, sources, limit: 1, filter: "chat");
            check(asyncTruncSnap.Items.Length == 1 &&
                asyncTruncSnap.Items[0].Kind == "question" &&
                asyncTruncSnap.Items[0].Prompt is { Resolved: true } &&
                asyncTruncSnap.Items[0].Prompt!.Questions[0].SelectedOther == "先用 Windows 电脑和小米手机验证" &&
                !asyncTruncSnap.Items[0].Detail.Contains("<send_user_message_question_reply>", StringComparison.OrdinalIgnoreCase),
                "Truncated rollout still synthesizes a clean resolved prompt card from <send_user_message_question_reply>");

            // 11) Idle Codex direct send suppresses transient queue_1.sqlite handoff row (never flashes 已排队 on 已完成 sessions)
            Write(codexQueueDb, """
                INSERT INTO queued_items VALUES
                  ('q-direct','async-thread-1','{"UserInput":{"content":[{"type":"text","text":"无线CarLife手机端怎么建立会话"}]}}',1,1798860792000,1798860792000);
                """);
            var idleCodexSess = asyncSess with { State = Session.Complete };
            SessionActivityReader.TrackImmediateCodexDispatch(idleCodexSess.Key, "无线CarLife手机端怎么建立会话");
            var idleDirectSnap = SessionActivityReader.ReadSnapshot(idleCodexSess, sources, limit: 10, filter: "chat");
            check(idleDirectSnap.Queued == null || idleDirectSnap.Queued.Length == 0,
                "Idle Codex immediate dispatch suppresses transient queue_1.sqlite handoff item from Queued tray");
            var runningDirectSnap = SessionActivityReader.ReadSnapshot(asyncSess, sources, limit: 10, filter: "chat");
            check(runningDirectSnap.Queued is { Length: 1 } && runningDirectSnap.Queued[0].Text == "无线CarLife手机端怎么建立会话",
                "Running Codex session still shows native queue_1.sqlite item in Queued tray");
        }
        finally { dir.Delete(true); }
    }
}
