// Keep the callback independent of network and UI timing. Safari may run at 44.1 kHz.
class PhoneMicProcessor extends AudioWorkletProcessor {
  constructor() {
    super();
    this.frame = new ArrayBuffer(964);
    this.view = new DataView(this.frame);
    this.index = 0;
    this.position = 0;
    this.previous = 0;
    this.peak = 0;
  }

  process(inputs) {
    const channel = inputs[0][0];
    if (!channel) {
      return true;
    }
    for (const current of channel) {
      while (this.position < 1) {
        const sample = this.previous + (current - this.previous) * this.position;
        const value = Math.max(-1, Math.min(1, sample));
        this.peak = Math.max(this.peak, Math.abs(value));
        this.view.setInt16(4 + this.index * 2, Math.round(value * 32767), true);
        this.index++;
        this.position += sampleRate / 48000;
        if (this.index === 480) {
          this.port.postMessage({ frame: this.frame, peak: this.peak, time: currentTime }, [this.frame]);
          this.frame = new ArrayBuffer(964);
          this.view = new DataView(this.frame);
          this.index = 0;
          this.peak = 0;
        }
      }
      this.position--;
      this.previous = current;
    }
    return true;
  }
}

registerProcessor('phone-mic', PhoneMicProcessor);
