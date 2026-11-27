// WebGL2 renderer for axis-aligned rectangles: one instanced draw call per frame.
// Instance layout (6 x 4 bytes): x, y, w, h (CSS px, float), rgba (u8 x4), style (u8: 1 = selected outline, 2 = dimmed).

const VERTEX = `#version 300 es
precision highp float;
layout(location=0) in vec2 corner;
layout(location=1) in vec4 rect;
layout(location=2) in vec4 color;
layout(location=3) in float style;
uniform vec2 viewport;
out vec4 vColor;
out vec2 vLocal;
out vec2 vSize;
flat out float vStyle;
void main() {
  vec2 p = rect.xy + corner * rect.zw;
  vLocal = corner * rect.zw;
  vSize = rect.zw;
  vColor = color;
  vStyle = style;
  gl_Position = vec4(p.x / viewport.x * 2.0 - 1.0, 1.0 - p.y / viewport.y * 2.0, 0.0, 1.0);
}`;

const FRAGMENT = `#version 300 es
precision highp float;
in vec4 vColor;
in vec2 vLocal;
in vec2 vSize;
flat in float vStyle;
uniform float dpr;
out vec4 outColor;
void main() {
  vec4 c = vColor;
  float onePx = 1.0 / dpr;
  // 1px separator on the right edge of rects wide enough to show it.
  if (vSize.x > 3.0 && vLocal.x > vSize.x - onePx) c.rgb *= 0.72;
  if (vStyle == 2.0) c = vec4(mix(c.rgb, vec3(0.13, 0.14, 0.16), 0.78), 1.0);
  if (vStyle == 1.0) {
    float edge = min(min(vLocal.x, vSize.x - vLocal.x), min(vLocal.y, vSize.y - vLocal.y));
    if (edge < 2.0) c = vec4(1.0, 1.0, 1.0, 1.0);
  }
  outColor = c;
}`;

export class RectRenderer {
  constructor(canvas) {
    const gl = canvas.getContext('webgl2', { antialias: false, alpha: false, preserveDrawingBuffer: false, powerPreference: 'high-performance' });
    if (!gl) throw new Error('WebGL2 is not available in this browser.');
    this.gl = gl;
    this.canvas = canvas;
    this.program = link(gl, VERTEX, FRAGMENT);
    this.uViewport = gl.getUniformLocation(this.program, 'viewport');
    this.uDpr = gl.getUniformLocation(this.program, 'dpr');

    this.vao = gl.createVertexArray();
    gl.bindVertexArray(this.vao);
    const corners = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, corners);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([0, 0, 1, 0, 0, 1, 1, 1]), gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);

    this.instances = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, this.instances);
    const stride = 24;
    gl.enableVertexAttribArray(1);
    gl.vertexAttribPointer(1, 4, gl.FLOAT, false, stride, 0);
    gl.vertexAttribDivisor(1, 1);
    gl.enableVertexAttribArray(2);
    gl.vertexAttribPointer(2, 4, gl.UNSIGNED_BYTE, true, stride, 16);
    gl.vertexAttribDivisor(2, 1);
    gl.enableVertexAttribArray(3);
    gl.vertexAttribPointer(3, 1, gl.UNSIGNED_BYTE, false, stride, 20);
    gl.vertexAttribDivisor(3, 1);
    gl.bindVertexArray(null);

    this.capacity = 0;
    this.f32 = null;
    this.u8 = null;
    this.count = 0;
    this.gpuCapacity = 0;
  }

  begin() { this.count = 0; }

  ensure(extra) {
    if (this.count + extra <= this.capacity) return;
    const capacity = Math.max(65536, (this.count + extra) * 2);
    const buffer = new ArrayBuffer(capacity * 24);
    const f32 = new Float32Array(buffer);
    if (this.f32) f32.set(this.f32.subarray(0, this.count * 6));
    this.f32 = f32;
    this.u8 = new Uint8Array(buffer);
    this.u32 = new Uint32Array(buffer);
    this.capacity = capacity;
  }

  /** rgba: 0xAABBGGRR as stored in memory (little endian). */
  push(x, y, w, h, rgba, style = 0) {
    if (this.count === this.capacity) this.ensure(1);
    const o = this.count * 6;
    this.f32[o] = x; this.f32[o + 1] = y; this.f32[o + 2] = w; this.f32[o + 3] = h;
    this.u32[o + 4] = rgba;
    this.u8[o * 4 + 20] = style;
    this.count++;
  }

  draw(width, height, dpr, background) {
    const gl = this.gl;
    gl.viewport(0, 0, this.canvas.width, this.canvas.height);
    gl.clearColor(background[0], background[1], background[2], 1);
    gl.clear(gl.COLOR_BUFFER_BIT);
    if (this.count === 0) return;
    gl.useProgram(this.program);
    gl.enable(gl.BLEND);
    gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
    gl.uniform2f(this.uViewport, width, height);
    gl.uniform1f(this.uDpr, dpr);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.instances);
    const bytes = this.count * 24;
    if (bytes > this.gpuCapacity) {
      this.gpuCapacity = this.capacity * 24;
      gl.bufferData(gl.ARRAY_BUFFER, this.gpuCapacity, gl.DYNAMIC_DRAW);
    }
    gl.bufferSubData(gl.ARRAY_BUFFER, 0, this.u8, 0, bytes);
    gl.bindVertexArray(this.vao);
    gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, this.count);
    gl.bindVertexArray(null);
  }
}

function link(gl, vertexSource, fragmentSource) {
  const program = gl.createProgram();
  for (const [type, source] of [[gl.VERTEX_SHADER, vertexSource], [gl.FRAGMENT_SHADER, fragmentSource]]) {
    const shader = gl.createShader(type);
    gl.shaderSource(shader, source);
    gl.compileShader(shader);
    if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(shader));
    gl.attachShader(program, shader);
  }
  gl.linkProgram(program);
  if (!gl.getProgramParameter(program, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(program));
  return program;
}
