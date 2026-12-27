#include "modal.hpp"
#include "ui.hpp"
#include "mm3_ui_api.h"
#include <RmlUi/Core/Elements/ElementFormControlInput.h>
#include <RmlUi/Core/StyleSheetContainer.h>
#include <SDL3/SDL.h>
#include <utility>
#include <sstream>

namespace ui::developer_tools {
namespace {
// 只由宿主 UI 线程调用。模拟线程永远不持有 RmlUi 对象。
bool enabled = false;
Rml::String request, response;
int session = 0;
class Panel final : public Modal {
    Rml::ElementList pages, tabs;
    int page = 0;
    Rml::String confirm;
    Uint64 deadline = 0;
    SDL_WindowID window = 0;
    bool started = false;
    using Input=Rml::ElementFormControlInput;
    Rml::String kind, targetRow, vehicle="0";
    int offset=0, lastPage=0;
    Rml::Element* element(const char* id) { return raw()->GetElementById(id); }
    Input* field(Rml::Element* parent,int i) {
        Rml::ElementList list;
        parent->QuerySelectorAll(list,"input");
        return i<int(list.size())?rmlui_dynamic_cast<Input*>(list[i]):nullptr;
    }
    void lookup(int n) {
        auto query=field(element("picker"),0)->GetValue();
        if(query.find('|')!=Rml::String::npos){status("搜索内容不能含竖线");return;}
        offset=std::max(0,std::min(n,lastPage));
        send("catalog|"+kind+"|"+query+"|"+std::to_string(offset)+"|"+vehicle,"");
    }
    void picker(const Rml::String& category,const Rml::String& car="0") {
        ++session;
        request.clear(); response.clear(); confirm.clear(); adding=false;
        bool refresh=kind=="parts" && category.empty();
        kind=category;
        vehicle=car;
        raw()->QuerySelector(".deck")->SetProperty("display",kind.empty()?"flex":"none");
        element("picker")->SetProperty("display",kind.empty()?"none":"flex");
        if(kind.empty()) {if(refresh)submit(pages[page]->QuerySelector("[data-op=inspectcar]"));else status("已返回，修改后请保存");return;}
        element("pick-title")->SetInnerRML((kind=="cargo" || kind=="parts")?"添加到战车 #"+escape_lines(vehicle):kind=="bag"?"添加到背包":"游戏数据库　/　名称或编号");
        element("results")->SetInnerRML("");
        field(element("picker"),0)->SetValue("");
        lookup(0);
    }
    void choose(Rml::Element* button,const Rml::String& cmd) {
        auto split=cmd.rfind('|');
        auto id=cmd.substr(7,split-7), extra=cmd.substr(split+1);
        auto label=button->GetParentNode()->QuerySelector(".name")->GetInnerRML();
        if(page==11) {auto category=kind; picker("");send("detail|"+category+"|"+id,"");return;}
        if(kind=="skill") {
            // 只暂存行的命令标识，不跨列表更新持有控件指针。
            Rml::ElementList buttons;
            element("report")->QuerySelectorAll(buttons,".save");
            for(auto* b:buttons) if(b->GetAttribute<Rml::String>("data-command","")==targetRow) {
                auto* row=b->GetParentNode();
                field(row,0)->SetValue(id); field(row,1)->SetValue(extra); field(row,2)->SetValue("0");
                row->QuerySelector(".name")->SetInnerRML("待保存　"+label.substr(0,label.find("　等级")));
                break;
            }
        } else if(kind=="item") {
            field(pages[page],0)->SetValue(id);
            field(pages[page],2)->SetValue(extra=="8"?"0":extra=="9"?"1":extra=="7"?"2":"3");
        } else if(kind=="gear") {
            field(pages[page],2)->SetValue(id);
            if(extra!="1") field(pages[page],1)->SetValue(extra=="2"?"3":extra=="3"?"4":extra=="5"?"5":extra=="4"?"6":"7");
            else if(field(pages[page],1)->GetValue()>"2") field(pages[page],1)->SetValue("0");
        } else if(kind=="map") {
            field(pages[page],0)->SetValue(id); field(pages[page],1)->SetValue(extra);
        }
        picker("");
        status("已选  "+label);
    }
    bool sleeping=false;
    void status(const Rml::String& message) { element(kind.empty()?"status":"pick-status")->SetInnerRML(escape_lines(message)); }
    void submit(Rml::Element* button) {
        if (!request.empty() || !button) return;
        if (button->GetParentNode()->GetParentNode()!=pages[page]) return;
        auto op = button->GetAttribute<Rml::String>("data-op", "");
        Rml::String command = op;
        Rml::ElementList fields;
        pages[page]->QuerySelectorAll(fields, "input");
        for (auto* field : fields) {
            auto* input = rmlui_dynamic_cast<Rml::ElementFormControlInput*>(field);
            if (!input) return;
            auto value = input->GetValue();
            if (value.find('|') != Rml::String::npos) { status("参数不能含竖线"); return; }
            command += "|" + value;
        }
        send(command,button->GetAttribute<Rml::String>("data-label", ""));
    }
    void send(const Rml::String& command,const Rml::String& label) {
        if(!request.empty()) return;
        auto op=command.substr(0,command.find('|'));
        static const Rml::String read = "|actors|actor|actorpreview|npchere|npcall|npcpage|npcinfo|routes|parked|shells|tuning|fleet|inspectcar|detail|catalog|overview|skills|player|bag|item|gear|wallet|cars|car|here|doors|search|shop|quote|rows|npc|glyph|raw|plan|vrows|seinfo|se|sestop|";
        if (read.find("|" + op + "|") == Rml::String::npos && (confirm != command || SDL_GetTicks() > deadline)) {
            confirm = command;
            deadline = SDL_GetTicks()+7000;
            status("7 秒内再次点击确认「" + label + "」" + (command.find("npc")==0 || command.find("save")==0 || command.find("add")==0 ? "" : "  " + command));
            return;
        }
        confirm.clear();
        response.clear();
        ++session;
        adding=op=="createpart" || op=="addbag" || op=="addcar";
        keepScroll=op=="savebag" || op=="saveskill";
        sleeping=op=="sleep" || op=="actorpreview";
        request = command;
        status("正在读取游戏状态…");
    }
    Rml::String markup() {
        if(response.find("@rows\n")!=0) return escape_lines(response);
        std::istringstream stream(response.substr(6));
        Rml::String line,out;
        while(std::getline(stream,line)) {
            std::istringstream parts(line);
            Rml::String cmd,name,label,value;
            if(!std::getline(parts,cmd,'\t') || !std::getline(parts,name,'\t') || !std::getline(parts,label,'\t')) continue;
            if(cmd.find_first_not_of("abcdefghijklmnopqrstuvwxyz|0123456789")!=Rml::String::npos) continue;
            bool header=cmd=="head";
            if(header && !kind.empty()) {
                auto marker=name.rfind(" / ");
                int pagesCount=1;
                if(marker!=Rml::String::npos) std::istringstream(name.substr(marker+3))>>pagesCount;
                lastPage=std::max(0,pagesCount-1);
                offset=std::min(offset,lastPage);
            }
            out+=header?"<div class='line heading'>":"<div class='line'>";
            out+=cmd.find("saveskill|")==0?"<div class='name skill-name'>":"<div class='name'>";
            out+=escape_lines(name)+"</div>";
            while(std::getline(parts,value,'\t')) {
                if(header || (cmd.find("tune|")==0 && value=="—")) out+="<div class='col'>"+escape_lines(value)+"</div>";
                else if((cmd.find("npcmove|")==0 || cmd.find("actormove|")==0) && value.find_first_not_of("-0123456789")==Rml::String::npos)
                    out+="<input class='xyz' type='text' maxlength='8' value='"+value+"'/>";
                else if(value.find_first_not_of("0123456789")==Rml::String::npos)
                    out+="<input type='text' maxlength='3' value='"+value+"'/>";
            }
            out+="<div class='"+Rml::String(header?"end":"save")+"' data-command='"+cmd+"' data-label='"+escape_lines(label)+"'>"+escape_lines(label)+"</div></div>";
        }
        return out;
    }
    bool keepScroll=false, adding=false;
    void select(int index) {
        ++session;
        response.clear(); request.clear();
        page = index;
        confirm.clear();
        for (int i = 0; i < int(pages.size()); ++i) {
            tabs[i]->SetClass("selected",i==index);
            pages[i]->SetProperty("display", i==index ? "block" : "none");
        }
        raw()->GetElementById("report")->SetInnerRML("");
        submit(pages[page]->QuerySelector(".op"));
    }
public:
    explicit Panel(Props props) : Modal(std::move(props)) {
        ++session;
        response.clear(); request.clear();
        auto css=Rml::Factory::InstanceStyleSheetFile("res/components/developer-tools/theme.rcss");
        if (css) {
            if (auto* base=raw()->GetStyleSheetContainer()) raw()->SetStyleSheetContainer(base->CombineStyleSheetContainer(*css));
            else raw()->SetStyleSheetContainer(css);
        }
        raw()->QuerySelectorAll(pages,".page");
        raw()->QuerySelectorAll(tabs,".tab");
        for (int i=0;i<int(tabs.size());++i)
            listen(tabs[i],Rml::EventId::Click,[this,i](Rml::Event&){select(i);});
        Rml::ElementList buttons;
        raw()->QuerySelectorAll(buttons,".op");
        for (auto* button:buttons)
            listen(button,Rml::EventId::Click,[this,button](Rml::Event&){submit(button);});
        if (auto* focused=SDL_GetKeyboardFocus()) {
            window=SDL_GetWindowID(focused);
            if (!SDL_TextInputActive(focused)) started=SDL_StartTextInput(focused);
        }
        Rml::ElementList pickers;
        raw()->QuerySelectorAll(pickers,"[data-kind]");
        for(auto* b:pickers) listen(b,Rml::EventId::Click,[this,b](Rml::Event&){
            auto k=b->GetAttribute<Rml::String>("data-kind","");
            auto id=(k=="cargo" || k=="parts")?field(pages[page],0)->GetValue():"0";
            if(id.empty() || id.find_first_not_of("0123456789")!=Rml::String::npos){status("请先选择战车");return;}
            picker(k,id);
        });
        listen(element("back"),Rml::EventId::Click,[this](Rml::Event&){picker("");});
        listen(element("lookup"),Rml::EventId::Click,[this](Rml::Event&){lookup(0);});
        listen(element("prev"),Rml::EventId::Click,[this](Rml::Event&){lookup(offset-1);});
        listen(element("next"),Rml::EventId::Click,[this](Rml::Event&){lookup(offset+1);});
        auto rowClick=[this](Rml::Event& e){
            auto* b=e.GetTargetElement();
            while(b && !b->IsClassSet("save") && !b->IsClassSet("skill-name")) b=b->GetParentNode();
            if(b && b->IsClassSet("skill-name")) {
                targetRow=b->GetParentNode()->QuerySelector(".save")->GetAttribute<Rml::String>("data-command","");
                picker("skill");return;
            }
            if(!b) return;
            auto cmd=b->GetAttribute<Rml::String>("data-command", "");
            if(cmd.find("npcpage|")==0 || cmd.find("npcinfo|")==0){
                auto query=field(pages[page],0)->GetValue();
                if(query.find('|')!=Rml::String::npos){status("参数不能含竖线");return;}
                send(cmd+"|"+query,"");return;
            }
            if(cmd.find("inspectcar|")==0){field(pages[page],0)->SetValue(cmd.substr(11));send(cmd,"");return;}
            if((cmd.find("fit|")==0 || cmd.find("unfit|")==0 || cmd.find("tune|")==0 || cmd.find("upgrade|")==0 || cmd.find("dual|")==0 || cmd.find("shell|")==0) && cmd.substr(cmd.find('|')+1,cmd.find('|',cmd.find('|')+1)-cmd.find('|')-1)!=field(pages[page],0)->GetValue()){status("车号已变化，请先刷新");return;}
            if(cmd.find("choose|")==0){choose(b,cmd);return;}
            if(cmd.find("vehicle|")==0){if(page==4)field(pages[page],0)->SetValue(cmd.substr(8));picker("cargo",cmd.substr(8));return;}
            Rml::ElementList inputs;
            b->GetParentNode()->QuerySelectorAll(inputs,"input");
            for(auto* field:inputs) {
                auto value=rmlui_dynamic_cast<Rml::ElementFormControlInput*>(field)->GetValue();
                const size_t start=((cmd.find("npcmove|")==0 || cmd.find("actormove|")==0) && !value.empty() && value[0]=='-')?1:0;
                if(value.size()<=start || value.find_first_not_of("0123456789",start)!=Rml::String::npos) {status("请检查整数参数");return;}
                cmd+="|"+value;
            }
            Rml::String params;
            if(cmd.find("npc")==0){
                for(auto* input:inputs)params+="  "+rmlui_dynamic_cast<Rml::ElementFormControlInput*>(input)->GetValue();
                auto query=field(pages[page],0)->GetValue();
                if(query.find('|')!=Rml::String::npos){status("参数不能含竖线");return;}
                cmd+="|"+query;
            }
            auto* name=b->GetParentNode()->QuerySelector(".name");
            send(cmd,b->GetAttribute<Rml::String>("data-label","")+(name?"  "+name->GetInnerRML():"")+params);
        };
        listen(element("report"),Rml::EventId::Click,rowClick);
        listen(element("results"),Rml::EventId::Click,rowClick);
        select(0);
        SDL_Log("[DEV] panel pages=%d actions=%d",int(pages.size()),int(buttons.size()));
    }
    ~Panel() override {
        if (started) if (auto* focused=SDL_GetWindowFromID(window)) SDL_StopTextInput(focused);
        request.clear(); response.clear();
    }
    void update() override {
        if (!confirm.empty() && SDL_GetTicks() > deadline) { confirm.clear(); status("确认超时，未执行操作"); }
        if(sleeping && request.empty() && response.empty()) {pop();return;}
        if(!response.empty()) {
            sleeping=false;
            auto* report=element(kind.empty()?"report":"results");
            if(adding) {
                status(response);
                response.clear();
                adding=false;
                Modal::update();
                return;
            }
            auto scroll=report->GetScrollTop();
            report->SetInnerRML(markup());
            report->SetScrollTop(keepScroll?scroll:0);
            keepScroll=false;
            response.clear();
            status(kind.empty()?"写入需再次点击同一操作　·　格号从 0 开始":"输入中文名称或完整 ID 后点搜索，添加需再次点击确认");
        }
        Modal::update();
    }
};
}
bool open() {
    if(!enabled) return false;
    Modal::Props props{};
    props.title="开发者工具";
    props.variant="dev-tools";
    if(!Rml::GetFileInterface()->LoadFile("res/components/developer-tools/panel.rml",props.bodyRml)) return false;
    props.actions.push_back({.label="返回游戏",.onPressed=[](Modal& m){m.pop();},.isDisabled={},.icon={}});
    push_document(std::make_unique<Panel>(std::move(props)));
    return true;
}
// 宿主每帧取走至多一条命令。返回缓冲只在下次调用前有效。
MM3_UI_API const char* mm3_dev_poll(int* id) {
    enabled=true;



    if(request.empty()) return nullptr;
    static Rml::String buffer;
    buffer=std::exchange(request,{});
    *id=session;
    return buffer.c_str();
}
MM3_UI_API void mm3_dev_reply(int id,const char* message) {
    if(id==session && message) response=message;
}
} // namespace ui::developer_tools