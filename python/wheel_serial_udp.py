from __future__ import annotations
import argparse
import socket
import sys
import time
import threading

try:
    import serial
except ImportError as exc:
    raise SystemExit("Install pyserial first: py -m pip install pyserial") from exc

BAUD = 115200
UDP_HOST = "127.0.0.1"
UDP_PORT = 46000

def parse_line(line: str) -> tuple[int, int, int] | None:
    parts = line.strip().split(",")
    if len(parts) != 3:
        return None
    try:
        encoder, gas, brake = (int(part) for part in parts)
    except ValueError:
        return None
    return encoder, gas, brake

def ffb_listener(ser):
    """Слушает UDP 46001 и пишет команды FFB в Arduino (без потери мелких вибраций)"""
    ffb_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    ffb_sock.bind(("127.0.0.1", 46001))
    print("FFB Listener started on UDP 46001")
    
    last_send_time = 0
    
    while True:
        try:
            data, _ = ffb_sock.recvfrom(1024)
            force_str = data.decode("ascii").strip()
            
            now = time.monotonic()
            # Отправляем не чаще 200 раз в секунду (каждые 5 мс)
            if now - last_send_time >= 0.005:
                ser.write(f"FFB,{force_str}\n".encode("ascii"))
                last_send_time = now
                
        except Exception as e:
            print(f"FFB Listener error: {e}")
            break

def main() -> int:
    parser = argparse.ArgumentParser(description="Arduino Serial to HIDMaestro UDP relay")
    parser.add_argument("port", help="Arduino COM port, for example COM5")
    args = parser.parse_args()

    try:
        with serial.Serial(args.port, BAUD, timeout=0.2) as ser, socket.socket(
            socket.AF_INET, socket.SOCK_DGRAM
        ) as udp:
            time.sleep(2.0) 
            ser.reset_input_buffer()
            print(f"Serial {args.port} @ {BAUD}; UDP -> {UDP_HOST}:{UDP_PORT}")
            print("Telemetry active. FFB active. Press Ctrl+C to stop.")
            
            threading.Thread(target=ffb_listener, args=(ser,), daemon=True).start()

            last_report = time.monotonic()
            count = 0
            while True:
                raw = ser.readline()
                if not raw:
                    continue
                values = parse_line(raw.decode("ascii", errors="ignore"))
                if values is None:
                    continue
                udp.sendto(
                    f"{values[0]},{values[1]},{values[2]}".encode("ascii"),
                    (UDP_HOST, UDP_PORT),
                )
                count += 1
                now = time.monotonic()
                if now - last_report >= 1.0:
                    print(f"ENC={values[0]:>7} GAS={values[1]:>4} BRAKE={values[2]:>4} UDP={count}/s")
                    count = 0
                    last_report = now
    except serial.SerialException as exc:
        print(f"Serial error: {exc}", file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        print("\nStopped.")
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
