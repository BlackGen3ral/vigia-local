package br.com.artho.vigialocal;

import java.io.*;
import java.net.URI;
import java.nio.file.*;

/** Watches a local service with the same connection code the phone uses. */
public final class LiveSocketTest {
    public static void main(String[] args) throws Exception {
        String origin = args[0], token = args[1];
        long limit = System.nanoTime() + Long.parseLong(args[2]) * 1_000_000_000L;
        try (LiveSocket refused = new LiveSocket(URI.create(origin + "/api/live/watch"), "c".repeat(64))) {
            throw new AssertionError("unknown token accepted");
        } catch (LiveSocket.Refused e) { if (e.status != 404) throw new AssertionError("status " + e.status); }
        int[] count = {0}; long[] bytes = {0}, first = {0}, latest = {0}; byte[][] sample = {null}; String[] state = {""};
        try (LiveSocket socket = new LiveSocket(URI.create(origin + "/api/live/watch?camera=1"), token)) {
            socket.listen(new LiveSocket.Listener() {
                @Override public void text(String message) { state[0] = message; System.out.println("estado: " + message); }
                @Override public void picture(byte[] data) throws IOException {
                    if (data[0] != 1 || (data[1] & 255) != 0xff || (data[2] & 255) != 0xd8) throw new AssertionError("not a picture of camera 1");
                    socket.send("ok");
                    latest[0] = System.nanoTime();
                    if (count[0]++ == 0) first[0] = latest[0];
                    bytes[0] += data.length;
                    sample[0] = data;
                    if (latest[0] > limit) socket.close();
                }
            });
        } catch (IOException e) { if (System.nanoTime() < limit) throw e; }
        if (count[0] < 10) throw new AssertionError("only " + count[0] + " pictures");
        double seconds = (latest[0] - first[0]) / 1e9;
        System.out.printf("%d imagens, %.1f por segundo, %.0f KB cada, %.1f MB por minuto%n", count[0], (count[0] - 1) / seconds, bytes[0] / 1024.0 / count[0], bytes[0] / seconds * 60 / 1e6);
        if (args.length > 3) Files.write(Path.of(args[3]), java.util.Arrays.copyOfRange(sample[0], 1, sample[0].length));
    }
}
