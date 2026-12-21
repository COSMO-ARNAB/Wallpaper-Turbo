const grid = document.querySelector("section");
const panel = document.querySelector("aside");
const settings = document.querySelector("#settings");
let cards = [], selected = 0, preferences = false;

let paused=false, layout=0, ready=false;
function sync(){
 if(ready)window.__TAURI__.core.invoke("preview",{index:selected,settings:preferences,paused,layout})
 .catch(error=>{panel.textContent=String(error);});
}
function photo(index) {
  const image = new Image();
  image.src = cards[index][1];
  image.alt = "";
  return image;
}

function renderPanel() {
  sync();
  const heading = document.createElement("h2");
  heading.textContent = preferences ? "Settings" : cards[selected][0];
  settings.textContent = preferences ? "Preview" : "Settings";
  settings.setAttribute("aria-pressed", String(preferences));
  if (!preferences) {
    panel.replaceChildren(photo(selected), heading);
    return;
  }
  const toggle = document.createElement("button");
  const update = () => {
    toggle.textContent = grid.classList.contains("compact") ? "Show titles" : "Hide titles";
  };
  toggle.onclick = () => { grid.classList.toggle("compact"); update(); };
  update();
  const playback=document.createElement("button"), fit=document.createElement("button");
  playback.textContent=paused?"Play (P)":"Pause (P)";
  fit.textContent="Layout · "+["Fill","Fit","Stretch"][layout]+" (F)";
  playback.onclick=()=>{paused=!paused;renderPanel();panel.children[2].focus();};
  fit.onclick=()=>{layout=(layout+1)%3;renderPanel();panel.children[3].focus();};
  panel.replaceChildren(heading,toggle,playback,fit);
}

function select(index) {
  grid.children[selected].setAttribute("aria-pressed", "false");
  selected = Math.max(0, Math.min(cards.length - 1, index));
  const tile = grid.children[selected];
  tile.setAttribute("aria-pressed", "true");
  tile.focus({ preventScroll: true });
  tile.scrollIntoView({ block: "nearest" });
  renderPanel();
}

async function start() {
  settings.disabled = true;
  if(await window.__TAURI__.core.invoke("material")!=="solid") document.documentElement.classList.add("wash");
  cards = await window.__TAURI__.core.invoke("library");
  grid.replaceChildren(...cards.map(([name], index) => {
    const tile = document.createElement("button");
    tile.setAttribute("aria-label", name);
    tile.setAttribute("aria-pressed", "false");
    const caption = document.createElement("span");
    caption.textContent = name;
    tile.append(photo(index), caption);
    tile.onclick = () => select(index);
    return tile;
  }));
  settings.disabled = false;
  settings.onclick = () => { preferences = !preferences; renderPanel(); };
  document.addEventListener("keydown", event => {
    if (event.ctrlKey || event.altKey || event.metaKey) return;
    const step = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -4, ArrowDown: 4 }[event.key];
    if (step) { event.preventDefault(); select(selected + step); }
    const shortcut = event.key.toLowerCase();
    if(shortcut==="p"){paused=!paused;renderPanel();}
    if(shortcut==="f"){layout=(layout+1)%3;renderPanel();}
    if (shortcut === "s") settings.click();
    if (event.key === "Escape" && preferences) settings.click();
    if (event.key === " " && preferences && grid.contains(event.target)) {
      event.preventDefault();
      panel.querySelector("button").click();
    }
  });
  select(0);
  await Promise.all(Array.from(document.images,image=>image.decode()));
  window.addEventListener("resize",sync);
  requestAnimationFrame(()=>requestAnimationFrame(()=>{ready=true;sync();}));
}

start().catch(error => { grid.textContent = String(error); });
