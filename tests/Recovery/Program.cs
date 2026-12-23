using Vigia;
static void Check(bool ok) { if (!ok) throw new Exception("Recovery test failed"); }
const string response = "RTSP/1.0 401 Unauthorized\r\nWWW-Authenticate: Digest realm=\"Login to ABCDEF9876543\", nonce=\"one\"";
string id = RecorderLocator.Fingerprint(response)!;
Check(id?.Length == 64);
Check(id == RecorderLocator.Fingerprint(response.Replace("one", "two")));
Check(id != RecorderLocator.Fingerprint(response.Replace("ABC","XYZ")));
Check(RecorderLocator.Fingerprint(response.Replace("ABCDEF9876543","admin")) == null);
Check(RecorderLocator.Fingerprint(response.Replace("401","200")) == null);
var ct = CancellationToken.None;
Check(await RecorderLocator.Nearby("192.168.1.103",554,id!,ct,
    (ip,_,_) => Task.FromResult(ip == "192.168.1.104" ? id : "other")) == "192.168.1.104");
Check(await RecorderLocator.Nearby("192.168.1.1",554,id!,ct,(ip,_,_) => {
    Check(ip.StartsWith("192.168.1.") && !ip.EndsWith(".0"));
    return Task.FromResult<string?>("other");
}) == null);
Check(await RecorderLocator.Nearby("192.168.1.254",554,id!,ct,(_,_,_) => Task.FromResult<string?>(id)) == null);
try { await RecorderLocator.Nearby("192.168.1.103",554,id!,new CancellationToken(true)); Check(false); }
catch (OperationCanceledException) { }
Console.WriteLine("Recovery tests passed");
