import signal
import sys
import threading


def main():
    if "--tile" in sys.argv:       # a script has a tile to fill in
        from .push import run_tile
        return run_tile(sys.argv)
    if "--alert" in sys.argv:      # another program has something to say
        from .push import run
        return run(sys.argv)
    from .config import Config
    from .engine import Engine
    if "--headless" in sys.argv:
        # No window and no desktop needed, for a PC without a screen. The pages come from hobodeck.json.
        engine, done = Engine(Config(), "--demo" in sys.argv), threading.Event()
        for s in (signal.SIGINT, signal.SIGTERM):
            signal.signal(s, lambda *a: done.set())
        engine.start()
        done.wait()
        engine.stop()
        return 0
    try:
        from .ui import App
    except (ImportError, ValueError) as e:
        print("HoboDeck's window needs GTK 4 and libadwaita: %s\nInstall those, or use --headless." % e, file=sys.stderr)
        return 1
    return App(Engine(Config(), "--demo" in sys.argv)).run(sys.argv)


if __name__ == "__main__":
    sys.exit(main())
