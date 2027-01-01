import assert from "node:assert/strict";
import { launch, mockedDesktop } from "./desktopHarness.mjs";

const { browser, files } = await launch();
const id = "ddfffeee-0011-4234-88ef-811111111111";
const thread = "bbfffeee-0011-4234-88ef-811111111111";
const tools = ["web_search", "read_page", "run_javascript"].map(name => ({
  type: "function", function: { name, description: "Local function " + name,
    parameters: { type: "object", properties: {}, additionalProperties: false } },
}));
const definition = { source: "language", pipeline: "text-generation", model: "Qwen/Qwen2.5-0.5B-Instruct",
  inputs: [{name:"prompt",kind:"text"}], outputs: [{name:"text",kind:"text"}],
  target: "Mixed", maxCostUsd: 0.015, toolPolicy: { version:1, tools, choice:"auto", parallel:true } };
const methods = ["tools:list","tools:manage","tools:search","tools:run","tools:cancel"];
const first = { id:"call_1",type:"function",function:{name:"run_javascript",arguments:'{"code":"return 6 * 7"}'} };
try {
  for (const mode of ["pc","phone","narrow"]) {
    const mobile = mode === "phone";
    const {context,page,state} = await mockedDesktop(browser, files, "Provider", "/settings", false,
      {mobile,bridgeMethods:methods});
    page.setDefaultTimeout(20000);
    await page.addInitScript(({tools,methods}) => {
      const invoke = window.DesktopBridge.invoke;
      const catalog = {tools:tools.map(definition => ({definition, schemaId:"sample",sensitive:true})), servers:[]};
      window.toolRequests = [];
      window.DesktopBridge.invoke = async (method,payload) => {
        if (method === "app:getVersion") return {...await invoke(method,payload), bridgeMethods:methods};
        if (method.startsWith("tools:")) {
          window.toolRequests.push([method,payload]);
          if (method === "tools:search")
            catalog.searchProvider = payload.provider === "remove" ? undefined : payload.provider;
          if (method === "tools:run") {
            const call = payload.request.call;
            const source = {url:"https://example.org/report",title:"Lab report"};
            const content = call.function.name === "web_search" ?
              JSON.stringify([source, {url:"javascript:void(0)",title:"Untrusted link"}]) :
              call.function.name === "read_page" ? JSON.stringify({...source,text:"Six groups of seven."}) : "42";
            return {toolCallId:call.id,content};
          }
          return catalog;
        }
        return invoke(method,payload);
      };
    },{tools,methods});
    const capture = async name => {
      if (process.env.IG_SCREENSHOTS) {
        const theme = mode !== "pc" ? "dark" : "light";
        const path = process.env.IG_SCREENSHOTS + "/tools-" + mode + "-" + name;
        const shot = file => page.screenshot({path:file+".png",animations:"disabled"});
        await shot(path);
        const other = theme === "dark" ? "light" : "dark";
        await page.emulateMedia({colorScheme:other});
        await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(()=>resolve()))));
        await shot(path+"-"+other);
        await page.emulateMedia({colorScheme:theme});
      }
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth),false);
    };
    if (mode !== "pc") {
      await page.setViewportSize({width:360,height:740});
      await page.emulateMedia({colorScheme:"dark"});
    }
    await page.reload();
    const button = name => page.getByRole("button",{name,exact:true});
    await button("Set Exa key").click();
    await button("Replace Exa key").click();
    await button("Set Brave Search key").click();
    await page.getByText("Brave Search connected",{exact:true}).waitFor();
    await capture("byok");
    await button("Add server").click();
    await page.getByLabel("Server name").fill("My research server");
    await page.getByLabel("Server address").fill("https://example.test/mcp?token=forbidden");
    await button("Connect").last().click();
    await page.getByText(/Use a public HTTPS/).waitFor();
    await page.getByLabel("Server address").fill("https://example.test/mcp");
    await capture("settings");
    await button("Remove key").click();
    await button("Confirm removal").click();
    await page.getByText(/Search is off/).waitFor();
    await button("Set Exa key").scrollIntoViewIfNeeded();
    await capture("no-key");
    const settings = await page.evaluate(() => window.toolRequests);
    assert.deepEqual(settings.filter(([m])=>m==="tools:search").map(([,p])=>p.provider),["exa","exa","brave","remove"]);
    assert.ok(settings.every(([m,p])=>m!=="tools:manage" && (m!=="tools:search" || Object.keys(p).length === 2)));
    const turns = [], sent = [];
    const vision = mode === "narrow" ? { source:"pipeline", pipeline:"image-text-to-text",model:"Qwen/Qwen3.5-0.8B",
      inputs:[{name:"image",kind:"image",format:"png,jpg",optional:true}, {name:"prompt",kind:"text",optional:true}] } : {};
    const studio = {template:{id,name:"Research",state:"Published",revision:1},definition:{...definition,...vision},version:1,
      conversations:[{id:thread,title:"Calculation",version:1,busy:false,updatedAtUtc:new Date().toISOString()}]};
    await page.route("**/api/studios**", async route => {
      const req=route.request(), url = new URL(req.url()).pathname;
      const headers = {"Access-Control-Allow-Origin":"http://127.0.0.1:43873","Access-Control-Allow-Headers":"authorization,content-type",
        "Access-Control-Allow-Methods":"GET,POST,OPTIONS"};
      if (req.method()==="OPTIONS") return route.fulfill({status:204,headers});
      const answer=json=>route.fulfill({json,headers});
      const body=req.postDataJSON();
      if (url.endsWith(id)) return answer(studio);
      if (url.endsWith(thread)) return answer({...studio,turns});
      if (url.endsWith("/quote")) return answer({quoteId:"test"});
      if (url.endsWith("/turns")){
        sent.push(body);
        const taskId=String(sent.length);
        if (!body.toolResponse)
          turns.push({...body,taskId,createdAt:new Date().toISOString(),files:[],status:"Completed",stepCount:1,totalUsd:0.01});
        else Object.assign(turns.at(-1),{taskId,stepCount:turns.at(-1).stepCount+1,totalUsd:turns.at(-1).totalUsd+0.01});
        return answer({taskId});
      }
      if (url.endsWith("/cancel")) {turns.at(-1).stopped = true; return answer({terminal:true});}
      if (url.includes("/turns/")) {
        const step = Number(url.split("/").at(-1));
        const completed = {terminal:true,status:"Completed",chargedUsd:"0.01"};
        const final = {2:"The result is 42.",7:"According to the report, 42.",9:"Action declined."}[step];
        if (final) return answer({...completed,items:[{outputs:{text:final}}]});
        const operation = {4:["web_search",{query:"Lab report"}],5:["read_page",{url:"https://example.org/report"}]}[step];
        const call = operation ? {type:"function",function:{name:operation[0],arguments:JSON.stringify(operation[1])}} : first;
        const stopped = turns.find(t=>t.taskId===String(step))?.stopped;
        return answer({...completed,items:[],toolCalls:stopped?undefined:[{...call,id:"call_"+step}]});
      }
      return answer([]);
    });
    await page.goto(new URL("/studio/"+id+"/conversations/"+thread,page.url()).href);
    const prompt = page.getByRole("textbox",{name:"prompt",exact:true});
    await prompt.waitFor();
    await capture("welcome");
    if (mode === "narrow") {
      const actionStyle = element => {
        const style = getComputedStyle(element);
        return [style.height,style.fontSize,style.fontWeight,style.color,style.gap,style.padding,style.borderWidth,
          element.querySelector("svg").getBoundingClientRect().width];
      };
      const addImage = page.locator("form label").filter({hasText:"Add image"});
      // capture() restores dark mode. Compare the settled colors, outside the CSS transition.
      await page.evaluate(async () => {
        await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
        await Promise.allSettled(document.getAnimations().filter(a => a instanceof CSSTransition).map(a => a.finished));
      });
      assert.deepEqual(await button("Tools").evaluate(actionStyle),await addImage.evaluate(actionStyle));
      assert.equal(await button("Send").isEnabled(),false);
      const buffer = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=","base64");
      await page.locator("form input[type=file]").first().setInputFiles({name:"chart.png",mimeType:"image/png",buffer});
      await button("Remove file").waitFor();
      assert.equal(await button("Send").isEnabled(),true);
      await capture("image-only");
      await button("Remove file").click();
      assert.equal(await button("Send").isEnabled(),false);
    }
    const send = async name => {
      await prompt.fill(name);
      await button("Tools").click();
      await page.getByRole("checkbox",{name:/Run JavaScript/}).check();
      if (mobile) {
        await page.setViewportSize({width:740,height:360});
        await capture("landscape");
        await page.setViewportSize({width:360,height:740});
      }
      await capture("selection");
      await button("Apply").click();
      await capture("compose");
      await prompt.press("Enter");
      await button("Allow once").waitFor();
      assert.equal(await button("Send").isDisabled(),true);
    };
    await send("What is six times seven?");
    const executed=()=>page.evaluate(()=>window.toolRequests.filter(([m])=>m==="tools:run").length);
    assert.equal(await executed(),0);
    await capture("review");
    await button("Allow once").click();
    await page.getByText("The result is 42.",{exact:true}).waitFor();
    assert.equal(await executed(),1);
    assert.deepEqual(sent[0].enabledTools,["run_javascript"]);
    assert.deepEqual(sent[1].toolResponse,{taskId:"1",results:[{tool_call_id:"call_1",content:"42"}]});
    assert.equal(sent[1].requestId,sent[0].requestId);
    await button("Recent tools").click();
    await capture("complete");
    await send("Second computation");
    await button("Stop response").click();
    await page.getByText(/Stopped on your device/).waitFor();
    assert.equal(await executed(),1);
    await page.reload();
    await page.getByText(/Stopped on your device/).waitFor();
    assert.equal(await executed(),0);
    assert.equal(sent.length,3);
    await capture("stopped");
    if (mode === "pc") {
      await prompt.fill("Find the lab report, read it and calculate the total.");
      await button("Tools").click();
      for (const name of [/Search the web/,/Read a web page/,/Run JavaScript/])
        await page.getByRole("checkbox",{name}).check();
      await button("Apply").click();
      await prompt.press("Enter");
      for (const heading of [/Search the web/,/Read a web page/,/Run JavaScript/]) {
        await page.getByRole("heading",{name:heading}).waitFor();
        await button("Allow once").click();
      }
      await page.getByText("According to the report, 42.",{exact:true}).waitFor();
      assert.equal(await executed(),3);
      assert.equal(sent[6].toolResponse.results[0].content,"42");
      await button("Recent tools").last().click();
      assert.equal(await page.getByRole("link",{name:/example.org · Lab report/}).count(),1);
      assert.equal(await page.getByRole("link",{name:/Untrusted link/}).count(),0);
      await capture("sources");
      await send("Do not run without approval.");
      await button("Decline").click();
      await page.getByText("Action declined.",{exact:true}).waitFor();
      assert.equal(await executed(),3);
      assert.match(sent[8].toolResponse.results[0].content,/declined/);
    }
    await page.route("**/api/models/inspect", route => {
      const headers = {"Access-Control-Allow-Origin":"http://127.0.0.1:43873","Access-Control-Allow-Headers":"authorization,content-type",
        "Access-Control-Allow-Methods":"POST,OPTIONS"};
      if (route.request().method()==="OPTIONS") return route.fulfill({status:204,headers});
      return route.fulfill({headers,json:{...definition,model:route.request().postDataJSON().model,...vision,toolPolicy:undefined,
        revision:"a".repeat(40),distributed:true,modelBytes:125829120,supportsTools:true}});
    });
    await page.goto(new URL("/api-access",page.url()).href);
    await page.getByRole("link",{name:"Templates",exact:true}).click();
    if (mobile) {
      assert.equal(await button("New template").count(),0);
      assert.deepEqual(state.browserErrors,[]);
      await context.close();
      console.log("PASS Android viewport, settings, approval, stop and passive reload.");
      continue;
    }
    await button("New template").click();
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("radio",{name:"Mixed",exact:true}).check();
    await button("Next").click();
    await dialog.getByLabel("Template name").fill("Tool-assisted chat");
    await dialog.getByText("Hugging Face",{exact:true}).click();
    await button("Chat").click();
    await button("Next").click();
    await dialog.getByText("Fix this value in the template").waitFor();
    await button("Next").click();
    const allowTools = dialog.getByRole("checkbox",{name:/Allow tools/});
    await allowTools.waitFor();
    assert.equal(await allowTools.isChecked(),false);
    assert.equal(await button("Tools").count(),0);
    await capture("template");
    await allowTools.check();
    await capture("template-ready");
    await button("Save draft").click();
    await dialog.waitFor({state:"hidden"});
    const saved = state.definitions.get(state.templates[0].id)[0];
    assert.equal(saved.allowTools,true);
    if (mode === "narrow") assert.equal(saved.pipeline,"image-text-to-text");
    assert.ok(!("toolPolicy" in saved) && !("tools" in saved));
    await button("Details").click();
    await dialog.getByText("Tools allowed").waitFor();
    await capture("details");
    assert.deepEqual(state.browserErrors,[]);
    await context.close();
    console.log("PASS",mode,"BYOK, selection, permission, one call, continuation, stop, passive reload and template.");
  }
} finally { await browser.close(); }
