(() => {
  const canvas = document.querySelector('#prompt');
  const ctx = canvas.getContext('2d');
  const reduced = matchMedia('(prefers-reduced-motion: reduce)');
  const pointer = { x: Infinity, y: Infinity };
  const particles = [];
  const colors = ['#efffd7', '#cbff83', '#a1ed65', '#e2ffa4'];
  let scale, centerX, centerY;
  let visible = false;
  let frame = 0;
  let previous = 0;
  let ripple = null;

  // Pre-render a tiny halo for each color so the glow scales with the canvas.
  const sprites = colors.map(color => {
    const sprite = document.createElement('canvas');
    sprite.width = sprite.height = 32;
    const pen = sprite.getContext('2d');
    const light = pen.createRadialGradient(16, 16, 0, 16, 16, 16);
    light.addColorStop(0, color);
    light.addColorStop(.16, color + 'ee');
    light.addColorStop(.25, color + '51');
    light.addColorStop(.55, color + '12');
    light.addColorStop(1, color + '00');
    pen.fillStyle = light;
    pen.fillRect(0, 0, 32, 32);
    return sprite;
  });

  function point(x, y, brightness, drift) {
    particles.push({
      x, y, brightness, drift,
      phase: Math.random() * Math.PI * 2,
      speed: .45 + Math.random() * 1.35,
      size: 3.6 + Math.random() ** 2 * 8.3,
      sprite: sprites[Math.floor(Math.random() * sprites.length)],
      offsetX: 0, offsetY: 0
    });
  }

  // A strip of light has a bright rim, a granular core and loose embers.
  function stroke(x1, y1, x2, y2, width) {
    const dx = x2 - x1;
    const dy = y2 - y1;
    const length = Math.hypot(dx, dy);
    for (let i = 0; i < length * 8; i++) {
      const position = Math.random();
      const rim = Math.random() < .24;
      const spill = Math.random() < .29;
      const side = Math.random() < .5 ? 1 : -1;
      const distance = side * (rim ? width / 2 : Math.random() * width / 2);
      const spread = spill ? 14 + Math.random() ** 3 * 130 : 3.8;
      const x = x1 + dx * position - dy / length * distance;
      const y = y1 + dy * position + dx / length * distance;
      point(x + (Math.random() - .5) * spread, y + (Math.random() - .5) * spread,
        spill ? .38 : rim ? .93 : .65, spill ? spread * .11 : 1.6);
    }
  }

  stroke(-165, -116, -31, 0, 37);
  stroke(-31, 0, -165, 116, 37);
  stroke(-10, 116, 175, 116, 35);
  for (let i = 0; i < 1350; i++) {
    const angle = Math.random() * 2 * Math.PI;
    const radius = Math.sqrt(Math.random());
    point(Math.cos(angle) * 313 * radius, Math.sin(angle) * 229 * radius,
      (1 - radius ** 3) * (.17 + Math.random() * .54), 5 + Math.random() * 12);
  }

  function resize() {
    const rect = canvas.getBoundingClientRect();
    const density = Math.min(devicePixelRatio, 2);
    canvas.width = Math.round(rect.width * density);
    canvas.height = Math.round(rect.height * density);
    centerX = canvas.width * .5;
    centerY = canvas.height * .495;
    scale = Math.min(canvas.width / 614, canvas.height / 453);
    ctx.setTransform(scale, 0, 0, scale, centerX, centerY);
    ctx.globalCompositeOperation = 'lighter';
    draw(performance.now());
  }

  function draw(time) {
    if (!scale) return;
    const t = reduced.matches ? 0 : time / 1000;
    ctx.clearRect(-centerX / scale, -centerY / scale, canvas.width / scale, canvas.height / scale);
    const wave = ripple ? (time - ripple.start) * .46 : 0;
    if (wave > 740) ripple = null;
    for (const p of particles) {
      const phase = p.phase + t * p.speed;
      const x = p.x + Math.sin(phase * .67) * p.drift;
      const y = p.y + Math.cos(phase * .83) * p.drift;
      let moveX = 0;
      let moveY = 0;
      if (!reduced.matches && (Number.isFinite(pointer.x) || ripple)) {
        const dx = x - (ripple || pointer).x;
        const dy = y - (ripple || pointer).y;
        const distance = Math.hypot(dx, dy) || 1;
        const push = ripple
          ? 46 * Math.max(0, 1 - Math.abs(distance - wave) / 75) * (1 - wave / 740)
          : 45 * Math.max(0, 1 - distance / 75) ** 2;
        moveX = push * dx / distance;
        moveY = push * dy / distance;
      }
      p.offsetX += (moveX - p.offsetX) * .18;
      p.offsetY += (moveY - p.offsetY) * .18;
      const size = p.size * (1 + .14 * Math.sin(phase));
      ctx.globalAlpha = p.brightness * (.71 + .29 * Math.cos(phase));
      ctx.drawImage(p.sprite, x + p.offsetX - size / 2, y + p.offsetY - size / 2, size, size);
    }
  }

  function animate(time) {
    if (time - previous >= 1000 / 40) {
      draw(time);
      previous = time;
    }
    frame = requestAnimationFrame(animate);
  }

  function updateMotion() {
    cancelAnimationFrame(frame);
    if (!visible || document.hidden) return;
    if (reduced.matches) resize();
    else frame = requestAnimationFrame(animate);
  }

  function locate(event) {
    const rect = canvas.getBoundingClientRect();
    pointer.x = ((event.clientX - rect.left) * canvas.width / rect.width - centerX) / scale;
    pointer.y = ((event.clientY - rect.top) * canvas.height / rect.height - centerY) / scale;
  }
  canvas.addEventListener('pointermove', locate);
  canvas.addEventListener('pointerleave', () => { pointer.x = Infinity; });
  canvas.addEventListener('pointerdown', event => {
    if (reduced.matches) return;
    locate(event);
    ripple = { ...pointer, start: performance.now() };
  });
  new ResizeObserver(resize).observe(canvas);
  new IntersectionObserver(([entry]) => {
    visible = entry.isIntersecting;
    updateMotion();
  }).observe(canvas);
  reduced.addEventListener('change', updateMotion);
  document.addEventListener('visibilitychange', updateMotion);
})();
