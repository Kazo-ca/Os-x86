// Os-x86 engine: draws the v86 guest screen on the canvas of an app's window (ADR 0002, chantier 5
// of the Android plan). Loaded by v86-worker.js with importScripts, after vga-text.js, which stays
// the only reader of v86's internal VGA fields (decision 218 A): this file only draws what it gets
// from OsX86VgaText.readCells() (text modes) and OsX86VgaText.graphics() (graphical modes).
//
// The canvas is an OffscreenCanvas the host transferred to the worker (v86-host.js attachCanvas).
// Its size is the picture's size in guest pixels: a text mode is drawn with 9x16 cells, the size of
// the VGA BIOS font; the window scales the canvas with CSS. 2D only: the GPU path is unkernel's.
"use strict";

(function (root) {
  const CELL_WIDTH = 9;
  const CELL_HEIGHT = 16;
  const GRAPHICS_FRAME_MS = 33; // about 30 pictures a second in a graphical mode
  const TEXT_FRAME_MS = 100; // a text screen changes slowly; the cursor blinks at 266 ms like v86's
  const BLINK_MS = 266;
  const MAX_PIXELS = 8192;
  // The 16 colours of the VGA text palette (the default DAC values of the VGA BIOS).
  const PALETTE = [
    "#000000", "#0000aa", "#00aa00", "#00aaaa", "#aa0000", "#aa00aa", "#aa5500", "#aaaaaa",
    "#555555", "#5555ff", "#55ff55", "#55ffff", "#ff5555", "#ff55ff", "#ffff55", "#ffffff",
  ];

  class Display {
    constructor() {
      this.canvas = null;
      this.context = null;
      this.emulator = null;
      this.graphics = null;
      this.size = null; // [cols or width, rows or height, bpp]
      this.timer = null;
      this.lastText = null;
      this.blinkOn = true;
      this.lastBlink = 0;
    }

    /** Takes the canvas of a window; the picture is drawn on it from now on. */
    attach(canvas) {
      this.canvas = canvas || null;
      this.context = canvas ? canvas.getContext("2d", { alpha: false }) : null;
      this.lastText = null;
      this.applySize();
      this.schedule();
    }

    /** Stops drawing; the canvas is forgotten (its window may be gone). */
    detach() {
      this.canvas = null;
      this.context = null;
      this.stop();
    }

    /** The emulator to draw, or null when the guest stopped. */
    setEmulator(emulator) {
      if (this.graphics) {
        this.graphics.release();
        this.graphics = null;
      }
      this.emulator = emulator || null;
      this.size = null;
      this.lastText = null;
      if (!this.emulator) {
        this.stop();
        this.clear();
      }
    }

    /** A VGA mode change ([cols, rows, 0] in a text mode, [width, height, bpp] otherwise). */
    setSize(size) {
      this.size = size;
      this.lastText = null;
      this.applySize();
      this.schedule();
    }

    /** The picture's size in pixels, or null before the guest set a mode. */
    pixels() {
      if (!this.size) {
        return null;
      }
      const text = this.size[2] === 0;
      const width = text ? this.size[0] * CELL_WIDTH : this.size[0];
      const height = text ? this.size[1] * CELL_HEIGHT : this.size[1];
      if (!(width > 0 && height > 0 && width <= MAX_PIXELS && height <= MAX_PIXELS)) {
        return null;
      }
      return [width, height];
    }

    applySize() {
      const pixels = this.pixels();
      if (!this.canvas || !pixels) {
        return;
      }
      if (this.canvas.width !== pixels[0] || this.canvas.height !== pixels[1]) {
        this.canvas.width = pixels[0];
        this.canvas.height = pixels[1];
        this.context = this.canvas.getContext("2d", { alpha: false });
      }
      this.clear();
    }

    clear() {
      if (this.context && this.canvas) {
        this.context.fillStyle = "#000";
        this.context.fillRect(0, 0, this.canvas.width, this.canvas.height);
      }
    }

    schedule() {
      if (this.timer !== null || !this.context || !this.emulator) {
        return;
      }
      const graphical = this.size && this.size[2] !== 0;
      this.timer = setTimeout(() => {
        this.timer = null;
        this.frame();
        this.schedule();
      }, graphical ? GRAPHICS_FRAME_MS : TEXT_FRAME_MS);
    }

    stop() {
      if (this.timer !== null) {
        clearTimeout(this.timer);
        this.timer = null;
      }
    }

    /** One picture; never throws (a broken frame must not stop the engine). */
    frame() {
      try {
        if (this.size && this.size[2] !== 0) {
          this.drawGraphics();
        } else {
          this.drawText();
        }
      } catch (error) {
        // The next frame tries again; the guest keeps running.
      }
    }

    drawGraphics() {
      if (!this.graphics) {
        this.graphics = root.OsX86VgaText.graphics(this.emulator, (layers) => this.drawLayers(layers));
        if (!this.graphics) {
          return;
        }
      }
      this.graphics.fill();
    }

    /** The layers of v86's screen_fill_buffer(), drawn the way its own screen adapter draws them. */
    drawLayers(layers) {
      if (!this.context) {
        return;
      }
      for (const layer of layers) {
        if (!layer || !layer.image_data) {
          continue;
        }
        this.context.putImageData(
          layer.image_data,
          layer.screen_x - layer.buffer_x,
          layer.screen_y - layer.buffer_y,
          layer.buffer_x,
          layer.buffer_y,
          layer.buffer_width,
          layer.buffer_height);
      }
    }

    drawText() {
      const screen = root.OsX86VgaText.readCells(this.emulator);
      if (!screen || screen.graphical) {
        return;
      }
      const now = Date.now();
      if (now - this.lastBlink >= BLINK_MS) {
        this.blinkOn = !this.blinkOn;
        this.lastBlink = now;
      }
      const key = screen.lines.join("\n") + "|" + screen.attributes.join(",") + "|" +
        (screen.cursor ? `${screen.cursor.row},${screen.cursor.col},${screen.cursor.visible}` : "") + "|" + (screen.blink ? this.blinkOn : "");
      if (key === this.lastText) {
        return;
      }
      this.lastText = key;
      const width = screen.cols * CELL_WIDTH;
      const height = screen.rows * CELL_HEIGHT;
      if (this.canvas.width !== width || this.canvas.height !== height) {
        this.canvas.width = width;
        this.canvas.height = height;
        this.context = this.canvas.getContext("2d", { alpha: false });
      }
      const context = this.context;
      context.textBaseline = "top";
      context.font = `${CELL_HEIGHT - 2}px monospace`;
      for (let row = 0; row < screen.rows; row++) {
        const line = screen.lines[row] || "";
        let start = 0;
        while (start < screen.cols) {
          const attribute = screen.attributes[row * screen.cols + start];
          let end = start + 1;
          while (end < screen.cols && screen.attributes[row * screen.cols + end] === attribute) {
            end++;
          }
          this.drawRun(context, line.slice(start, end), start, row, end - start, attribute, screen.blink);
          start = end;
        }
      }
      const cursor = screen.cursor;
      if (cursor && cursor.visible && this.blinkOn) {
        const attribute = screen.attributes[cursor.row * screen.cols + cursor.col];
        context.fillStyle = PALETTE[attribute & 0x0f];
        context.fillRect(cursor.col * CELL_WIDTH, cursor.row * CELL_HEIGHT + CELL_HEIGHT - 3, CELL_WIDTH, 2);
      }
    }

    /** A run of cells with the same attribute: background, then the characters squeezed into the cells. */
    drawRun(context, text, col, row, count, attribute, blink) {
      const background = blink ? (attribute >> 4) & 0x07 : (attribute >> 4) & 0x0f;
      const hidden = blink && (attribute & 0x80) !== 0 && !this.blinkOn;
      const x = col * CELL_WIDTH;
      const y = row * CELL_HEIGHT;
      context.fillStyle = PALETTE[background];
      context.fillRect(x, y, count * CELL_WIDTH, CELL_HEIGHT);
      if (hidden || text.trim() === "") {
        return;
      }
      context.fillStyle = PALETTE[attribute & 0x0f];
      context.fillText(text, x, y + 1, count * CELL_WIDTH);
    }
  }

  root.OsX86VgaDisplay = { Display, CELL_WIDTH, CELL_HEIGHT, PALETTE };
})(typeof self !== "undefined" ? self : globalThis);
