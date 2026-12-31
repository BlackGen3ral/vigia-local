package br.com.artho.vigialocal;

import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.security.*;
import java.util.*;
import javax.net.ssl.*;

/** A small WebSocket client (RFC 6455) for the live picture. Plain Java, so it is also tested on a computer. */
final class LiveSocket implements Closeable {
    interface Listener {
        void text(String message) throws IOException;
        void picture(byte[] data) throws IOException;
    }
    static final class Refused extends IOException {
        final int status;
        Refused(int status) { super("HTTP " + status); this.status = status; }
    }

    private static final int MAX_MESSAGE = 512 * 1024, IDLE_MS = 15000;
    private final int idle;
    private final Socket socket;
    private final InputStream input;
    private final OutputStream output;
    private final SecureRandom random = new SecureRandom();

    LiveSocket(URI address, String token) throws IOException { this(address, token, IDLE_MS); }

    /** idle: how long to stay quiet before asking whether the other side is still there. */
    LiveSocket(URI address, String token, int idle) throws IOException {
        this.idle = idle;
        boolean secure = "wss".equals(address.getScheme());
        int port = address.getPort() > 0 ? address.getPort() : secure ? 443 : 80;
        Socket plain = new Socket();
        Socket ready = plain;
        try {
            plain.connect(new InetSocketAddress(address.getHost(), port), 8000);
            plain.setSoTimeout(IDLE_MS);
            plain.setTcpNoDelay(true);
            if (secure) {
                SSLSocket tls = (SSLSocket) ((SSLSocketFactory) SSLSocketFactory.getDefault()).createSocket(plain, address.getHost(), port, true);
                ready = tls;
                SSLParameters parameters = tls.getSSLParameters();
                parameters.setEndpointIdentificationAlgorithm("HTTPS"); // the certificate must belong to this host
                tls.setSSLParameters(parameters);
                tls.startHandshake();
            }
            input = new BufferedInputStream(ready.getInputStream(), 32 * 1024);
            output = ready.getOutputStream();
            handshake(address, token);
        } catch (IOException | RuntimeException e) {
            ready.close();
            plain.close();
            throw e;
        }
        socket = ready;
        socket.setSoTimeout(idle);
    }

    private void handshake(URI address, String token) throws IOException {
        byte[] nonce = new byte[16];
        random.nextBytes(nonce);
        String key = Base64.getEncoder().encodeToString(nonce);
        String path = address.getRawPath() + (address.getRawQuery() == null ? "" : "?" + address.getRawQuery());
        String host = address.getHost() + (address.getPort() > 0 ? ":" + address.getPort() : "");
        output.write(("GET " + path + " HTTP/1.1\r\nHost: " + host + "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: " + key +
            "\r\nSec-WebSocket-Version: 13\r\nAuthorization: Bearer " + token + "\r\nUser-Agent: VigiaLocal-Android\r\n\r\n").getBytes(StandardCharsets.US_ASCII));
        output.flush();
        String[] status = line().split(" ");
        Map<String, String> headers = new HashMap<>();
        for (String line; !(line = line()).isEmpty();) {
            int colon = line.indexOf(':');
            if (colon > 0) headers.put(line.substring(0, colon).trim().toLowerCase(Locale.ROOT), line.substring(colon + 1).trim());
            if (headers.size() > 100) throw new IOException("Resposta inesperada.");
        }
        int code;
        try { code = Integer.parseInt(status[1]); } catch (RuntimeException e) { throw new IOException("Resposta inesperada."); }
        if (code != 101) throw new Refused(code);
        try {
            byte[] digest = MessageDigest.getInstance("SHA-1").digest((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").getBytes(StandardCharsets.US_ASCII));
            if (!Base64.getEncoder().encodeToString(digest).equals(headers.get("sec-websocket-accept"))) throw new IOException("Resposta inesperada.");
        } catch (NoSuchAlgorithmException e) { throw new IOException(e); }
    }

    private String line() throws IOException {
        StringBuilder line = new StringBuilder();
        for (int next; (next = input.read()) != '\n';) {
            if (next < 0) throw new EOFException();
            if (line.length() > 8192) throw new IOException("Resposta inesperada.");
            if (next != '\r') line.append((char) next);
        }
        return line.toString();
    }

    /** Delivers messages on this thread until the connection ends. */
    void listen(Listener listener) throws IOException {
        ByteArrayOutputStream message = new ByteArrayOutputStream(48 * 1024);
        boolean binary = false, waitingPong = false;
        while (true) {
            int first;
            try { first = input.read(); }
            catch (SocketTimeoutException quiet) {
                // Nothing arrived for a while: ask once, and give up if there is still no answer.
                if (waitingPong) throw quiet;
                waitingPong = true;
                socket.setSoTimeout(IDLE_MS);
                frame(9, new byte[0]);
                continue;
            }
            if (first < 0) return;
            if (waitingPong) { waitingPong = false; socket.setSoTimeout(idle); }
            int second = octet(), kind = first & 15;
            long length = second & 127;
            if (length == 126) length = octet() << 8 | octet();
            else if (length == 127) { length = 0; for (int i = 0; i < 8; i++) length = length << 8 | octet(); }
            if ((second & 128) != 0 || (first & 0x70) != 0 || length < 0 || length + message.size() > MAX_MESSAGE) throw new IOException("Mensagem inválida.");
            byte[] data = new byte[(int) length];
            for (int read = 0; read < data.length;) {
                int count = input.read(data, read, data.length - read);
                if (count < 0) throw new EOFException();
                read += count;
            }
            if (kind == 8) { try { frame(8, data); } catch (IOException ignored) { } return; }
            if (kind == 9) { frame(10, data); continue; }
            if (kind == 10) continue;
            if (kind != 0) { message.reset(); binary = kind == 2; }
            message.write(data);
            if ((first & 128) == 0) continue;
            if (binary) listener.picture(message.toByteArray());
            else listener.text(new String(message.toByteArray(), StandardCharsets.UTF_8));
            message.reset();
        }
    }

    private int octet() throws IOException {
        int value = input.read();
        if (value < 0) throw new EOFException();
        return value;
    }

    void send(String message) throws IOException { frame(1, message.getBytes(StandardCharsets.UTF_8)); }

    private synchronized void frame(int kind, byte[] data) throws IOException {
        if (data.length > 125) throw new IOException("Mensagem longa demais.");
        byte[] mask = new byte[4], bytes = new byte[6 + data.length];
        random.nextBytes(mask);
        bytes[0] = (byte) (128 | kind);
        bytes[1] = (byte) (128 | data.length);
        System.arraycopy(mask, 0, bytes, 2, 4);
        for (int i = 0; i < data.length; i++) bytes[6 + i] = (byte) (data[i] ^ mask[i & 3]);
        output.write(bytes);
        output.flush();
    }

    @Override public void close() { try { socket.close(); } catch (IOException ignored) { } }
}
