"use strict";

const states = {
  working: ["Codex работает", "Значок виден, пока выполняется задача."],
  success: ["Задача завершилась", "Зелёный значок остаётся на 20 секунд."],
  approval: ["Codex ждёт разрешения", "Оранжевый значок появляется, когда Codex сообщает о запросе доступа."],
  error: ["Задача завершилась с ошибкой", "Красный значок остаётся на минуту."],
  recent: ["Codex ожидает задачу", "Синее улыбающееся лицо видно первые 10 минут ожидания."],
  idle: ["Codex давно ждёт задачу", "После 10 минут ожидания лицо становится нейтральным."],
  closed: ["Codex закрыт", "Серый значок показывает, что приложение закрыто."]
};

const scene = document.querySelector("#scene");
const face = document.querySelector("#face");
const label = document.querySelector("#state-label");
const note = document.querySelector("#state-note");
const buttons = [...document.querySelectorAll(".dock button")];

for (const button of buttons) {
  button.addEventListener("click", () => {
    const state = button.dataset.face;
    if (scene.dataset.state === state) return;
    scene.dataset.state = state;
    face.src = "assets/" + state + ".png";
    [label.textContent, note.textContent] = states[state];
    for (const other of buttons) other.setAttribute("aria-pressed", String(other === button));
  });
}
